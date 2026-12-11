using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Level Editor mode, laid out as the Python studio's: the palette on the left, the scene with a fly
/// camera in the middle, the scene tree and the selected piece on the right.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "we also need a level editor".) FIRST STAGE: a level is a list of placed game
/// meshes (which archive / chunk, where, turned how far, how big), saved as JSON in
/// <c>levels/&lt;name&gt;.level.json</c> beside the studio. Place from the palette, select, drag to move,
/// turn, scale, duplicate, delete, undo/redo, fly around.
/// <para>NOT YET (the Python studio has them, its backend is Python): terrain, water, grass,
/// triggers, enemies and pickups, and EXPORTING the level as a mod the launcher installs.</para>
/// Keys (the Python editor's): hold M2 to look, WASD fly, Q/E down/up, Shift faster, wheel to dolly,
/// F frame the scene; left-click selects, drag moves; R the rotate tool, Shift+R turns 15°, Del or Backspace deletes, Ctrl+D
/// duplicates, Ctrl+Z / Ctrl+Y undo / redo, Ctrl+S saves, Esc stops placing.
/// </remarks>
public partial class StudioWindow
{
    /// <summary>One piece of the level: what it is (for saving) and how it is placed (for drawing).</summary>
    sealed class LevelItem
    {
        public string Scene = "", Archive = "", File = "";
        public int Vertex, Index;
        public string Entity = "";                 // a named prop (Python studio entity id) instead of an archive mesh
        public Placed P = new();
        public JsonObject Mesh = new();
        /// <summary>The Python project's own entry for this prop (kept whole when the project is saved); a copy has none.</summary>
        public JsonObject? Py;
        /// <summary>A breakable's kind (the template's group key) and what it drops; "" for an ordinary piece.</summary>
        public string Breakable = "";
        public Dictionary<string, int> Loot = [];
        /// <summary>An enemy's kind (Enemies.Kinds, e.g. "samurai_sword"): built as one of the template's own samurai, not as a prop.</summary>
        public string Enemy = "";

        /// <summary>The same piece again (placing, duplicating): everything copied, the transform too.</summary>
        public LevelItem Copy() => new()
        {
            Scene = Scene, Archive = Archive, File = File, Vertex = Vertex, Index = Index, Entity = Entity, Mesh = Mesh,
            Breakable = Breakable, Loot = new(Loot), Enemy = Enemy,
            P = new Placed { Key = P.Key, Label = P.Label, Pos = P.Pos, RotY = P.RotY, Scale = P.Scale, Basis = P.Basis, AssetBasis = P.AssetBasis },
        };
    }

    JsonObject? _terrain, _spawn;              // carried from an imported .mnstudio scene (shown, not edited yet)
    int _terrainGen;

    readonly SceneView _lView = new() { };
    readonly List<LevelItem> _level = [];
    string? _levelName;
    bool _levelDirty;
    LevelItem? _sel;
    readonly Stack<string> _undo = new(), _redo = new();

    // palette
    readonly TextBox _palSearch = Inp("Search the palette…");
    readonly TextBlock _palState = Hint("—");
    List<int> _palShown = [];
    LevelItem? _ghost;                         // the piece being placed, following the cursor

    // right column
    readonly ListBox _tree = new();
    List<(string Kind, LevelItem? It)> _treeRows = [];
    string? _selWhole;                         // "terrain" / "spawn" when one of those is picked in the tree
    bool _treeShift;                           // Shift was down for the last press in the tree
    readonly ListBox _levelList = new();
    readonly TextBlock _levelHint = Hint("");
    bool _levelListSync;
    readonly StackPanel _props = new();
    readonly NumericUpDown _px = NumBox(), _py = NumBox(), _pz = NumBox(), _prot = NumBox(15), _pscale = NumBox(0.1m);
    bool _syncing;

    // centre
    Border? _emptyCard;
    readonly Grid _lCentre = new();

    static NumericUpDown NumBox(decimal step = 10m)
    {
        var n = new NumericUpDown { Increment = step, FormatString = "0.##", ShowButtonSpinner = false, Minimum = -1_000_000, Maximum = 1_000_000 };
        n.Classes.Add("num");
        return n;
    }


    Control BuildLevel()
    {
        _lView.Mode = SceneView.CameraMode.Fly;
        _lView.MirrorZ = true;                  // the game's world is left-handed: draw it as the game does
        _palPreview.MirrorZ = true;
        _lView.ScenePressed += OnScenePressed;
        _lView.SceneDragged += OnSceneDragged;
        _lView.SceneReleased += OnSceneReleased;
        _lView.SceneHover += OnSceneHover;

        // ── left: the palette ──
        _palSearch.TextChanged += (_, _) => FilterPalette();
        var chips = PaletteChips();
        var palTop = new StackPanel
        {
            Children =
            {
                Lab("▤  Palette"), _palSearch, WithTop(chips, 8),
                WithTop(_palState, 8),
                WithTop(Hint("Pick a piece, then click the ground to place it. Esc stops placing."), 6),
                Lab("Pieces", 12),
            },
        };
        var left = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(palTop, Dock.Top);
        left.Children.Add(palTop);
        var preview = BuildPalettePreview();
        DockPanel.SetDock(preview, Dock.Bottom);
        left.Children.Add(preview);
        left.Children.Add(AssetGrid());

        // ── centre: the scene, its tool strip, the help card, the empty state ──
        var help = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14), IsHitTestVisible = false,
            Child = new TextBlock
            {
                FontSize = 11, Foreground = Brush.Parse("#9C8C74"), Margin = new Thickness(6, 2), LineHeight = 17,
                Text = "M2 hold to look · WASD fly, Q/E down/up, Shift faster · wheel to dolly · Alt+drag orbit · F frame scene\n"
                     + "click selects · hold left + drag a box for several (Shift adds) · ⛰🖌🛤💧🌿🚩 ground tools in the bar · drag an arrow to move · R rotate tool (drag a ring) · Shift+R turns 15° · Del or Backspace · Ctrl+D · Ctrl+Z/Y",
            },
        };
        help.Classes.Add("float");
        var newBtn = new Button { Content = "✦  New level" }; newBtn.Classes.Add("primary");
        newBtn.Click += (_, _) => NewLevelDialog();
        var openBtn = Sbtn("Open project…", false);
        openBtn.Click += (_, _) => _ = OpenProjectDialog();
        _emptyCard = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "No level open", FontSize = 15, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = "Open a Mod Studio project (.mnstudio) to work on its levels, or start a new one.", FontSize = 12, Foreground = Brush.Parse("#9C8C74"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 14) },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Children = { newBtn, openBtn } },
                },
            },
        };
        _emptyCard.Classes.Add("empty");
        _lCentre.Children.Add(_lView);
        _lCentre.Children.Add(BuildLevelBar());
        _lCentre.Children.Add(_marquee);
        _lCentre.Children.Add(help);
        _lCentre.Children.Add(_emptyCard);

        // ── right: the scene tree and the selected piece ──
        _tree.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            int i = _tree.SelectedIndex;
            var row = i >= 0 && i < _treeRows.Count ? _treeRows[i] : default;
            if (row.Kind == "head") { _syncing = true; _tree.SelectedIndex = TreeIndexOf(); _syncing = false; return; }
            if (row.Kind == "item" && row.It is not null && _treeShift) { ToggleMulti(row.It); return; }
            _multi.Clear();
            _selWhole = row.Kind is "terrain" or "spawn" ? row.Kind : null;
            Select(row.It);
        };
        foreach (var n in new[] { _px, _py, _pz, _prot, _pscale }) n.ValueChanged += (_, _) => PropsEdited();
        _tree.MaxHeight = 360;
        _tree.AddHandler(PointerPressedEvent, (_, e) => _treeShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _levelList.MaxHeight = 220;
        _levelList.SelectionChanged += async (_, _) => await PickLevelFromList();
        var lvNew = Sbtn("＋ New"); lvNew.Click += (_, _) => NewLevelDialog();
        var lvRen = Sbtn("Rename"); lvRen.Click += (_, _) => RenameLevelDialog();
        var lvDel = Sbtn("Delete"); lvDel.Click += (_, _) => DeleteLevelDialog();
        var lvImp = Sbtn("Open project…"); lvImp.Click += async (_, _) => await OpenProjectDialog();
        ToolTip.SetTip(lvImp, "Open a Mod Studio project (.mnstudio): its levels are listed here");
        var rightCol = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                Lab("▤  Levels"), _levelList,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 8, 0, 0), Children = { lvNew, lvRen, lvDel } },
                WithTop(lvImp, 6),
                WithTop(_levelHint, 6),
                Lab("Scene tree", 18), _tree, Lab("Selected", 18), _props,
            },
        };
        ShowProps();

        KeyDown += OnLevelKey;
        AddHandler(KeyDownEvent, (_, e) => FlyKey(e, true), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => FlyKey(e, false), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        return Columns(Side(left, true), _lCentre, Side(new ScrollViewer { Content = rightCol }, false));
    }

    void LevelActivated()
    {
        Status(viewer: "ready", right: "fly camera");
        var newLvl = Tb("✦  New", NewLevelDialog); ToolTip.SetTip(newLvl, "A new level in this project");
        _actions.Children.Add(newLvl);
        ProjectActions();
        var play = Tb("▶  Build & Play", () => _ = BuildAndPlay());
        play.Classes.Add("primary");
        ToolTip.SetTip(play, "Build every level of the project into the game and start it — then press C and type load <name>");
        _actions.Children.Add(play);
        ShowLevelState();
        RefreshLevelList();
        EnsureLibrary(FillSources, s => SetHint(_palState, s, ""));
        EnsureBreakables();                     // the template's barrels and vases, read in the background
        if (Program.ImportFile is { } imp && _levelName is null) { Program.ImportFile = null; _ = OpenAndMaybeSave(imp); }
        else if (Program.StartLevel && _levelName is null) StartTestLevel();
        else if (Program.Arg("--new-level") is { } nl && _levelName is null) _ = TestNewLevel(nl);
    }

    /// <summary>After an import added archives: the palette's source list again.</summary>
    void LevelLibraryChanged() { if (_levelView is not null) FillSources(); }

    void RenameLevelDialog()
    {
        if (_levelName is null) { Toast("Open the level to rename first."); return; }
        var name = Inp(_levelName);
        name.Text = _levelName;
        var note = Hint("Letters, digits, _ and - only.");
        var ok = new Button { Content = "Rename" }; ok.Classes.Add("primary");
        var cancel = new Button { Content = "Cancel" }; cancel.Classes.Add("sbtn");
        cancel.Click += (_, _) => CloseDialog();
        ok.Click += (_, _) =>
        {
            var n = (name.Text ?? "").Trim();
            if (n.Length == 0 || n.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '-'))) { SetHint(note, "Use letters, digits, _ and - only.", "bad"); return; }
            if (n == _levelName) { CloseDialog(); return; }
            if (LevelNameTaken(n)) { SetHint(note, "This project already has a level of that name.", "bad"); return; }
            _levelName = n;
            if (_projCur >= 0) _projLevels[_projCur]["name"] = n;
            _levelDirty = true;
            CloseDialog(); RefreshLevelList(); ShowLevelState();
        };
        ShowDialog(SmallDialog("Rename level", Lab("New name"), name, WithTop(note, 8), Buttons(cancel, ok)));
        name.Focus();
    }

    void DeleteLevelDialog()
    {
        if (_levelName is null) { Toast("Open the level to delete first."); return; }
        var del = new Button { Content = "Delete" }; del.Classes.Add("primary");
        var cancel = new Button { Content = "Cancel" }; cancel.Classes.Add("sbtn");
        cancel.Click += (_, _) => CloseDialog();
        string doomed = _levelName;
        del.Click += (_, _) =>
        {
            if (_projCur >= 0) _projLevels.RemoveAt(_projCur);
            CloseLevel();
            _levelDirty = true;
            CloseDialog();
            Toast("'" + doomed + "' removed from the project — the file keeps it until you save.");
        };
        ShowDialog(SmallDialog("Delete level", Hint("Remove '" + doomed + "' from " + ProjTitle + "? The project file keeps it until you save."), Buttons(cancel, del)));
    }

    Border SmallDialog(string title, params Control[] body)
    {
        var sp = new StackPanel { Children = { new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 16) } } };
        foreach (var b in body) sp.Children.Add(b);
        var box = new Border { Child = sp };
        box.Classes.Add("dialog");
        return box;
    }

    static StackPanel Buttons(params Control[] bs)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        foreach (var b in bs) p.Children.Add(b);
        return p;
    }

    void ShowLevelState()
    {
        if (_emptyCard is not null) _emptyCard.IsVisible = _levelName is null;
        Project(ProjTitle, (_levelDirty ? "UNSAVED" : _projRoot is null ? "LEVEL EDITOR" : "SAVED") + (_levelName is null ? "" : " · " + _levelName + " · " + _level.Count + " PIECES"));
        Status(level: _levelName ?? "—", selected: _sel?.P.Label ?? "—");
    }

    // ── the palette ─────────────────────────────────────────────────────────────────────────

    List<JsonObject> _palNamed = [];

    /// <summary>
    /// The palette's props: the library's, then every prop of every level of the game (the catalogue).
    /// The per-level raw mesh lists the Python studio's scan gave ("C01 / …" in a Source list) are gone
    /// from the palette (the author 2026-12-04: "under all there is still a bunch of meshesh under the diffrent
    /// levels"): every one of those meshes is a catalogue asset now, named, pictured and with its hitbox.
    /// Levels that already hold such a piece still load and build it.
    /// </summary>
    void FillSources() => FillPalette();

    void FillPalette()
    {
        _palNamed = NamedProps();
        EnsureBreakables();
        FilterPalette();
    }

    /// <summary>
    /// The tiles of the chosen tab. ALL is everything: spawn, terrain, breakables, enemies and every
    /// asset of the game (engine helpers and character bodies too, labelled); PROPS leaves out the
    /// helpers and bodies. No cap: the grid only builds the rows on screen.
    /// </summary>
    void FilterPalette()
    {
        var q = (_palSearch.Text ?? "").Trim();
        _palShown = [-1, -2];
        var rows = new List<string> { "Spawn point  (player start)", "Terrain  (default, 50 × 50 m)" };
        AddBreakableRows(rows, q);
        AddEnemyRows(rows, q);
        if (_palCat is "breakables" or "enemies")
        {
            SetHint(_palState, _palCat == "enemies"
                ? "Each enemy is one of the level's own samurai, switched on where you put him."
                : "Each breakable takes one of the level's own breakable groups — loot and all.", "ok");
            ShowTiles(rows);
            return;
        }
        bool every = _palCat == "all";
        // ⚠ NO DUPLICATES (the author 2026-12-02: "why is there a duplicate barrel and vase inside all
        // tab"): a prop whose mesh IS a breakable kind is that breakable, listed once, there
        var brk = _brkKinds?.Select(k => k.Asset).OfType<string>().ToHashSet() ?? [];
        var terms = q.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // the props whose NAME matches first, then the ones that only match by texture or level
        var byName = new List<int>(); var byOther = new List<int>();
        for (int i = 0; i < _palNamed.Count; i++)
        {
            var e = _palNamed[i];
            if (brk.Contains(Str(e, "id"))) continue;
            if (!every && (e["helper"] is not null || e["character"] is not null)) continue;
            if (terms.Length == 0) { byName.Add(i); continue; }
            var name = Str(e, "name").ToLowerInvariant();
            if (terms.All(name.Contains)) { byName.Add(i); continue; }
            var hay = Str(e, "q");
            if (hay.Length > 0 && terms.All(hay.Contains)) byOther.Add(i);
        }
        int matched = 0;
        foreach (var i in byName.Concat(byOther)) { _palShown.Add(i); rows.Add(Str(_palNamed[i], "name")); matched++; }
        SetHint(_palState, $"{matched:N0} {(every ? "game assets" : "props")}" + (terms.Length == 0 ? " · search a name or a texture: snow, bamboo, C09…" : ""), "ok");
        ShowTiles(rows);
        // the catalogue is this studio's own, read from the game: built the first time it is missing
        var ga = Path.Combine(Api.AppDir, "game assets");
        if (!MiniNinjas.Studio.IO.CatalogueBuild.HaveOwn(ga)) StartCatalogueBuild();
        else if (!MiniNinjas.Studio.IO.CatalogueBuild.ThumbsCurrent(ga)) StartCatalogueBuild(picturesOnly: true);
    }

    async Task StartPlacingSafe()
    {
        try { await StartPlacing(); }
        catch (Exception e) { Toast("could not pick that piece: " + e.Message); App.Log("StartPlacing", e); }
    }

    /// <summary>A library entity whose parts wear character materials (asset.json material_name under Characters/).</summary>
    static bool IsCharacterAsset(string id)
    {
        try
        {
            var f = Path.Combine(Api.AppDir, "game assets", "entities", id, "asset.json");
            if (!File.Exists(f) || JsonNode.Parse(File.ReadAllText(f))?["parts"] is not JsonArray parts || parts.Count == 0) return false;
            int ch = parts.OfType<JsonObject>().Count(p => (p["material_name"]?.ToString() ?? "").StartsWith("Characters/", StringComparison.OrdinalIgnoreCase));
            return ch * 2 > parts.Count;
        }
        catch { return false; }
    }

    async Task StartPlacing()
    {
        int r = _pickOverride ?? -1;
        _pickOverride = null;
        if (r < 0 || r >= _palShown.Count) return;
        int pick = _palShown[r];
        if (pick == -1)
        {
            EnsureSpawnMeshIn(_palPreview);
            _ = ShowPreview(SpawnKey, "Spawn point", () => Task.FromResult(_palPreview.Info(SpawnKey)));
            if (_levelName is null) { Toast("Start or open a level first."); return; }
            if (_spawn is not null) { Toast("This level already has a spawn point — drag its marker, or pick it in the scene tree to move or turn it."); return; }
            if (_ghost is not null) StopPlacing();
            _placingSpawn = true;
            Status(right: "click the ground to put the spawn point · Esc stops");
            return;
        }
        if (pick <= EnemyBase && EnemyBase - pick < MiniNinjas.Studio.IO.Enemies.Kinds.Length)
        {
            await StartPlacingEnemy(MiniNinjas.Studio.IO.Enemies.Kinds[EnemyBase - pick]);
            return;
        }
        if (pick <= BrkBase && _brkKinds is { } kinds && BrkBase - pick < kinds.Count)
        {
            var kind = kinds[BrkBase - pick];
            if (kind.Asset is { } ka && Directory.Exists(Path.Combine(Api.AppDir, "game assets", "entities", ka)))
                _ = ShowPreview("entity:" + ka, kind.Label, () => LoadParts(_palPreview, "entity:" + ka, () => _api.EntityParts(ka)));
            else _palPreviewLab.Text = kind.Label + " — breakable";
            if (_levelName is null) { Toast("Start or open a level first."); return; }
            if (_tool != "select") SetTool("select");
            _placingSpawn = false;
            Status(viewer: "loading…");
            _ghost = await BreakableGhost(kind);
            Status(viewer: "ready");
            if (_ghost is null) { Toast("that breakable could not be read"); return; }
            Status(right: $"placing {kind.Label} (breakable) — click the ground · Esc stops");
            Redraw(); _lView.Focus();
            return;
        }
        if (pick == -2)
        {
            _palPreviewLab.Text = "Terrain — a flat 50 × 50 m ground, sculpt it with ▲";
            _palPreview.SetItems([], null);
            if (_levelName is null) { Toast("Start or open a level first."); return; }
            AddDefaultTerrain();
            return;
        }
        if (pick < 0 || pick >= _palNamed.Count) return;
        var pe = _palNamed[pick];
        string pid = Str(pe, "id"), pname = Str(pe, "name");
        // a catalogue prop comes into the library the moment it is picked (le_place_catalogue)
        if (!await EnsureImported(pe)) return;
        _ = ShowPreview("entity:" + pid, pname, () => LoadParts(_palPreview, "entity:" + pid, () => _api.EntityParts(pid)));
        if (IsCharacterAsset(pid))
        {
            Toast($"\"{pname}\" is a character's body, not a prop — the game crashes drawing one as scenery, so Build & Play leaves it out.");
            _palPreviewLab.Text = pname + " — a character (can't be placed as a prop)";
            return;
        }
        if (_levelName is null) { Toast("Start or open a level first — the preview shows it meanwhile."); return; }
        if (_tool != "select") SetTool("select");
        _placingSpawn = false;
        string id = pid, name = pname;
        Status(viewer: "loading…");
        var ei = await LoadParts(_lView, "entity:" + id, () => _api.EntityParts(id));
        Status(viewer: "ready");
        if (ei is null) { Toast("that prop could not be read"); return; }
        _ghost = new LevelItem { Entity = id, P = new Placed { Key = "entity:" + id, Label = name, Ghost = true, AssetBasis = EntityBasis(id) } };
        // a barrel from the props IS the breakable barrel: same mesh, so it is built as one, loot and all
        EnsureBreakables();
        for (int w = 0; w < 200 && _brkKinds is null; w++) await Task.Delay(100);
        if (KindForEntity(id) is { } bk) { _ghost.Breakable = bk.Key; _ghost.Loot = new(bk.Loot); }
        Status(right: "placing " + name + " — click the ground · Esc stops");
        Redraw();
        _lView.Focus();
    }

    void StopPlacing()
    {
        _ghost = null;
        ClearPicked();
        Status(right: "fly camera");
        Redraw();
    }

    // ── the scene: pointer ──────────────────────────────────────────────────────────────────

    bool _dragMoved;
    string? _dragBefore;

    void OnSceneHover(Point p)
    {
        if (_ghost is null) { if (_tool == "select") GizmoHover(p); else ToolHover(p); return; }
        if (_lView.Ground(p) is { } g) { _ghost.P.Pos = new Vector3(Snap(g.X), g.Y, Snap(g.Z)); _lView.Refresh(); }
    }

    static float Snap(float v) => MathF.Round(v / 5f) * 5f;          // 5 cm, so pieces line up without a fuss

    void OnScenePressed(Point p, KeyModifiers mods)
    {
        if (_levelName is null) { _lView.BeginOrbit(p); return; }
        _pressMods = mods;
        if (_tool != "select") { ToolPress(p, mods); return; }
        if (_placingSpawn)
        {
            if (_lView.Ground(p) is not { } sg) return;
            Remember();
            SetSpawn(sg, 0);
            _placingSpawn = false;
            _sel = null; _multi.Clear(); _selWhole = "spawn";
            Changed(null);
            Status(right: "fly camera");
            Toast("Spawn placed");
            return;
        }
        if (_ghost is not null)
        {
            // drop a copy where the ghost stands, and keep placing the same piece
            if (_lView.Ground(p) is { } g) _ghost.P.Pos = new Vector3(Snap(g.X), g.Y, Snap(g.Z));
            if (_ghost.Breakable.Length > 0 && !BreakableRoom(_ghost.Breakable, out var full)) { Toast(full); return; }
            Remember();
            var it = _ghost.Copy();
            _level.Add(it);
            Changed(select: it);
            return;
        }
        SelectPress(p, mods);
    }

    void OnSceneDragged(Point p)
    {
        if (_stroking || _ptDragging) { ToolDrag(p); return; }
        SelectDrag(p);
    }

    KeyModifiers _pressMods;

    void OnSceneReleased(Point p)
    {
        if (_stroking || _ptDragging) { ToolRelease(); return; }
        SelectRelease(p);
    }

    /// <summary>
    /// WASD / QE / arrows / Shift to the camera, from the WINDOW (tunnelling, before any list or
    /// box sees them) -- except while typing in a text or number box, and arrows inside a list.
    /// </summary>
    void FlyKey(KeyEventArgs e, bool down)
    {
        if (_mode != "level") return;
        if (e.Source is TextBox || (e.Source as Control)?.FindAncestorOfType<NumericUpDown>() is not null) return;
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right && (e.Source as Control)?.FindAncestorOfType<ListBox>(true) is not null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;             // Ctrl+D / Ctrl+S are commands
        if (_lView.FlyKey(e.Key, down)) e.Handled = true;
    }

    // ── the scene: keys ─────────────────────────────────────────────────────────────────────

    void OnLevelKey(object? sender, KeyEventArgs e)
    {
        if (_mode != "level" || _levelName is null) return;
        if (e.Source is TextBox || (e.Source as Control)?.FindAncestorOfType<NumericUpDown>() is not null) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Escape:
                if (_tool != "select") SetTool("select");
                else if (_placingSpawn) { _placingSpawn = false; Status(right: "fly camera"); }
                else if (_ghost is not null) StopPlacing();
                else { _multi.Clear(); _selWhole = null; Select(null); RefreshTree(); }
                break;
            case Key.Delete when _tool is "path" or "water" or "zone": RemovePoint(); break;
            case Key.Back or Key.Enter when _tool is "path" or "water" or "zone": RemovePoint(); break;
            // Backspace deletes the selection too (the author 2026-12-08), as on a laptop that has no Delete key
            case Key.Delete or Key.Back: DeleteSelection(); break;
            // R picks the rotate tool (again: back to move); Shift+R turns the selection 15° (the author 2026-12-08)
            case Key.R when !ctrl && shift: Turn(15); break;
            case Key.R when !ctrl:
                if (_tool != "select") SetTool("select");
                SetTurnTool(!_gizmoRing);
                break;
            case Key.F when !ctrl: FrameScene(); break;
            case Key.D when ctrl: Duplicate(); break;
            case Key.Z when ctrl: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.S when ctrl: SaveLevel(); break;
            default: return;
        }
        e.Handled = true;
    }

    // ── editing ─────────────────────────────────────────────────────────────────────────────

    void Select(LevelItem? it)
    {
        _sel = it;
        _multi.Clear();
        _syncing = true;
        if (it is not null) _selWhole = null;
        _tree.SelectedIndex = TreeIndexOf();
        _syncing = false;
        ShowProps();
        Redraw();
        Status(selected: it?.P.Label ?? "—");
    }

    void Turn(float deg)
    {
        if (_ghost is not null) { _ghost.P.RotY = (_ghost.P.RotY + deg) % 360; _lView.Refresh(); return; }
        var all = AllSelected().ToList();
        if (all.Count == 0) return;
        Remember();
        foreach (var it in all) TurnInPlace(it, deg);
        _levelDirty = true;
        Redraw(); ShowProps(); ShowLevelState();
    }

    /// <summary>
    /// Turn one piece about the upright through its own centre. A pivot-mode piece just adds to its
    /// yaw (its pivot is on that upright); an origin-mode one (imported, or tilted with the rotate
    /// tool) turns its matrix AND swings its origin round the centre, so it does not wander off.
    /// </summary>
    void TurnInPlace(LevelItem it, float deg)
    {
        it.P.RotY = ((it.P.RotY + deg) % 360 + 360) % 360;
        if (it.P.Basis is not { } b) return;
        var r = Matrix4x4.CreateRotationY(deg * MathF.PI / 180f);
        if (_lView.Info(it.P.Key) is { } m) { var (lo, hi) = it.P.WorldBox(m); var c = (lo + hi) / 2; it.P.Pos = Vector3.Transform(it.P.Pos - c, r) + c; }
        it.P.Basis = b * r;
    }

    void DeleteSelected() => DeleteSelection();

    void Duplicate()
    {
        if (_sel is null) return;
        if (_sel.Breakable.Length > 0 && !BreakableRoom(_sel.Breakable, out var full)) { Toast(full); return; }
        Remember();
        var copy = _sel.Copy();
        copy.P.Pos += new Vector3(100, 0, 100);
        _level.Add(copy);
        Changed(select: copy);
    }

    void PropsEdited()
    {
        if (_syncing || _sel is null) return;
        Remember();
        _sel.P.Pos = new Vector3((float)(_px.Value ?? 0), (float)(_py.Value ?? 0), (float)(_pz.Value ?? 0));
        float rot = (float)(_prot.Value ?? 0);
        if (_sel.P.Basis is not null && rot != _sel.P.RotY)
        {
            TurnInPlace(_sel, rot - _sel.P.RotY);                      // a matrix piece turns by the change (its origin swings)
            _syncing = true;
            _px.Value = (decimal)Math.Round(_sel.P.Pos.X, 2); _py.Value = (decimal)Math.Round(_sel.P.Pos.Y, 2); _pz.Value = (decimal)Math.Round(_sel.P.Pos.Z, 2);
            _syncing = false;
        }
        _sel.P.RotY = rot;
        _sel.P.Scale = Math.Clamp((float)(_pscale.Value ?? 1), 0.01f, 100f);
        _levelDirty = true;
        _lView.Refresh();
        ShowLevelState();
    }

    void ShowProps()
    {
        _props.Children.Clear();
        if (_sel is not null && _multi.Count > 0)
        {
            int n = _multi.Count + 1;
            _props.Children.Add(new TextBlock { Text = $"{n} pieces selected", FontSize = 14, FontWeight = FontWeight.SemiBold });
            _props.Children.Add(Hint("Drag any of them to move them together. Shift-click adds or drops a piece."));
            var delAll = Sbtn($"Delete all {n}"); delAll.Click += (_, _) => DeleteSelection();
            _props.Children.Add(WithTop(delAll, 12));
            return;
        }
        if (_sel is null)
        {
            if (_selWhole == "terrain" && _terrain is not null) { ShowTerrainProps(); return; }
            if (_selWhole == "spawn" && _spawn is not null) { ShowSpawnProps(); return; }
            _props.Children.Add(Hint("Nothing selected. Click a piece in the scene, or in the tree above."));
            return;
        }
        _syncing = true;
        _px.Value = (decimal)_sel.P.Pos.X; _py.Value = (decimal)_sel.P.Pos.Y; _pz.Value = (decimal)_sel.P.Pos.Z;
        _prot.Value = (decimal)_sel.P.RotY; _pscale.Value = (decimal)_sel.P.Scale;
        _syncing = false;
        Control Xyz(string label, NumericUpDown x, NumericUpDown y, NumericUpDown z)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*") };
            void Put(NumericUpDown n, int col, string axis)
            {
                n.Margin = new Thickness(0); n.Watermark = axis;
                // ⚠ OUT OF ITS OLD PARENT FIRST: removing it after adding it to the new one took it
                // straight back out again, and the three boxes showed empty
                if (n.Parent is Panel old) old.Children.Remove(n);
                var wrap = new DockPanel { Children = { new TextBlock { Text = axis, FontSize = 10, Foreground = Brush.Parse("#6F6350"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 5, 0), [DockPanel.DockProperty] = Dock.Left }, n } };
                Grid.SetColumn(wrap, col); g.Children.Add(wrap);
            }
            Put(x, 0, "X"); Put(y, 2, "Y"); Put(z, 4, "Z");
            return new StackPanel { Children = { Lab(label, 10), g } };
        }
        foreach (var n in new[] { _px, _py, _pz, _prot, _pscale }) if (n.Parent is Panel p) p.Children.Remove(n);
        _props.Children.Add(new TextBlock { Text = _sel.P.Label, FontSize = 14, FontWeight = FontWeight.SemiBold });
        _props.Children.Add(Hint(_sel.Breakable.Length > 0 ? "Breakable — smash it open in game" : _sel.Entity.Length > 0 ? "Prop" : $"{_sel.Scene} / {_sel.Archive}"));
        _props.Children.Add(Xyz("Position (cm)", _px, _py, _pz));
        var rs = new Grid { ColumnDefinitions = new ColumnDefinitions("*,10,*") };
        var rot = new StackPanel { Children = { Lab("Turn (°)", 10), _prot } };
        var scl = new StackPanel { Children = { Lab("Scale", 10), _pscale } };
        Grid.SetColumn(scl, 2);
        rs.Children.Add(rot); rs.Children.Add(scl);
        _props.Children.Add(rs);
        var dup = Sbtn("Duplicate"); dup.Click += (_, _) => Duplicate();
        var del = Sbtn("Delete"); del.Click += (_, _) => DeleteSelected();
        var frame = Sbtn("Frame"); frame.Click += (_, _) => FrameOn(_sel);
        _props.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 14, 0, 0), Children = { dup, del, frame } });
        if (_sel.Breakable.Length > 0) LootPanel(_sel);
    }

    /// <summary>Something changed: dirty, the tree, the view, the selection.</summary>
    void Changed(LevelItem? select)
    {
        _levelDirty = true;
        RefreshTree();
        Select(select);
        ShowLevelState();
    }

    /// <summary>
    /// The scene tree as the Python editor has it: Terrain, Player (the spawn point), then everything
    /// placed. (the author 2026-11-30: "scenetree is missing the default terrain".)
    /// </summary>
    void RefreshTree()
    {
        _syncing = true;
        var rows = new List<(string Kind, LevelItem? It, Control C)>();
        static Control Head(string t) { var h = new TextBlock { Text = t.ToUpperInvariant(), Margin = new Thickness(0, 6, 0, 0), IsHitTestVisible = false }; h.Classes.Add("lab"); return h; }
        Control Row(string glyph, string name, string sub, string kind = "", LevelItem? it = null)
        {
            var d = new TextBlock { Text = sub, FontSize = 10.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            var del = new Button { Content = "Delete", FontSize = 10.5, Padding = new Thickness(7, 1) };
            del.Classes.Add("sbtn"); del.Classes.Add("small");
            del.Click += (_, e) => { e.Handled = true; DeleteRow(kind, it); };
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { d, del } };
            DockPanel.SetDock(right, Dock.Right);
            var dock = new DockPanel { Children = { right, new TextBlock { Text = glyph + "  " + name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center } } };
            return it is not null && _multi.Contains(it) ? new Border { Background = Brush.Parse("#5A2618"), BorderBrush = Brush.Parse("#D24B2C"), BorderThickness = new Thickness(2, 0, 0, 0), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 0, 0, 0), Child = dock } : dock;
        }
        if (_terrain is not null)
        {
            rows.Add(("head", null, Head("Terrain")));
            rows.Add(("terrain", null, Row("▦", "Terrain", TerrainSize(), "terrain")));
        }
        if (_spawn is not null)
        {
            rows.Add(("head", null, Head("Player")));
            var sp = _spawn["pos"] as JsonArray;
            rows.Add(("spawn", null, Row("☗", "Spawn point", sp is { Count: 3 } ? string.Join(", ", sp.Select(v => Math.Round(Num0(v)).ToString())) : "", "spawn")));
        }
        if (_level.Count > 0 && rows.Count > 0) rows.Add(("head", null, Head($"In the scene · {_level.Count}")));
        for (int i = 0; i < _level.Count; i++)
        {
            var at = _level[i].P.Pos;
            rows.Add(("item", _level[i], Row($"{i + 1}.", _level[i].P.Label, $"{Math.Round(at.X)}, {Math.Round(at.Y)}, {Math.Round(at.Z)}", "item", _level[i])));
        }
        if (rows.Count == 0) rows.Add(("head", null, Head("Empty scene — pick something in the palette")));
        _treeRows = [.. rows.Select(r => (r.Kind, r.It))];
        _tree.ItemsSource = rows.Select(r => r.C).ToList();
        _tree.SelectedIndex = TreeIndexOf();
        _syncing = false;
    }

    int TreeIndexOf() => _sel is not null ? _treeRows.FindIndex(r => r.It == _sel)
                       : _selWhole is { } k ? _treeRows.FindIndex(r => r.Kind == k) : -1;

    string TerrainSize() => _terrain is null ? "" :
        $"{Math.Round(Num0(_terrain["w"]))}×{Math.Round(Num0(_terrain["h"]))}×{Math.Round(Num0(_terrain["d"]))}";

    void ShowTerrainProps()
    {
        var t = _terrain!;
        _props.Children.Add(new TextBlock { Text = "Terrain", FontSize = 14, FontWeight = FontWeight.SemiBold });
        int cells = (int)Num0(t["cells"]);
        var at = t["pos"] as JsonArray;
        _props.Children.Add(Hint($"{TerrainSize()} cm · {cells}×{cells} cells"));
        if (at is { Count: 3 }) _props.Children.Add(WithTop(Hint($"corner at {string.Join(", ", at.Select(v => Math.Round(Num0(v)).ToString()))}"), 4));
        if (t["ground"] is JsonObject g && g["name"]?.ToString() is { Length: > 0 } gn) _props.Children.Add(WithTop(Hint($"ground: {gn}"), 4));
        int paths = (t["paths"] as JsonArray)?.Count ?? 0, grass = (t["grass"] as JsonArray)?.Count ?? 0, water = (t["water"] as JsonArray)?.Count ?? 0;
        if (paths + grass + water > 0) _props.Children.Add(WithTop(Hint($"{paths} path(s) · {grass} grass patch(es) · {water} water"), 4));
        // the footprint (le_resize_terrain / lvlSizeEdit): Length (Z), Width (X), Height (the slab)
        NumericUpDown Sz(double v) { var n = NumBox(100m); n.Value = (decimal)Math.Round(v); n.MinWidth = 0; n.Minimum = 100; n.Maximum = 200000; return n; }
        var sd = Sz(Num0(t["d"], 5000)); var sw = Sz(Num0(t["w"], 5000)); var sh = Sz(Num0(t["h"], 40)); sh.Minimum = 0; sh.Increment = 10;
        void SizeEdited()
        {
            if (_syncing) return;
            ResizeTerrain((double)(sw.Value ?? 0), (double)(sd.Value ?? 0), (double)(sh.Value ?? 0));
        }
        foreach (var n in new[] { sd, sw, sh }) { n.LostFocus += (_, _) => SizeEdited(); n.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) SizeEdited(); }; }
        var sg = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*") };
        foreach (var (n, col, ax) in new[] { (sd, 0, "Length"), (sw, 2, "Width"), (sh, 4, "Height") })
        {
            var wrap = new StackPanel { Children = { new TextBlock { Text = ax, FontSize = 10, Foreground = Brush.Parse("#6F6350"), Margin = new Thickness(2, 0, 0, 3) }, n } };
            Grid.SetColumn(wrap, col); sg.Children.Add(wrap);
        }
        _props.Children.Add(Lab("Size (cm)", 10)); _props.Children.Add(sg);
        _props.Children.Add(WithTop(Hint("Typing a size re-grids the terrain (its shape is resampled). To grow it WITHOUT touching what is there, use Expand."), 6));
        _props.Children.Add(ExpandPanel());
        var frame = Sbtn("Frame"); frame.Click += (_, _) => { if (_lView.Info("terrain:" + _terrainGen) is { } m) _lView.FrameBounds(m.Min, m.Max); };
        var sculpt = Sbtn("▲ Sculpt"); sculpt.Click += (_, _) => SetTool("sculpt");
        var del = Sbtn("Delete"); del.Click += (_, _) => DeleteRow("terrain", null);
        _props.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 14, 0, 0), Children = { sculpt, frame, del } });
    }

    void ShowSpawnProps()
    {
        var sp = _spawn!;
        _props.Children.Add(new TextBlock { Text = "Spawn point", FontSize = 14, FontWeight = FontWeight.SemiBold });
        _props.Children.Add(Hint("Where the player starts the level. Drag its marker in the scene, or type a place."));
        var pa = sp["pos"] as JsonArray;
        NumericUpDown N(double v, decimal step) { var n = NumBox(step); n.Value = (decimal)Math.Round(v, 1); n.MinWidth = 0; return n; }
        var x = N(Num0(pa?[0]), 10); var y = N(Num0(pa?[1]), 10); var z = N(Num0(pa?[2]), 10); var yaw = N(Num0(sp["yaw"]), 15);
        void Edited()
        {
            if (_syncing) return;
            Remember();
            SetSpawn(new Vector3((float)(x.Value ?? 0), (float)(y.Value ?? 0), (float)(z.Value ?? 0)), (double)(yaw.Value ?? 0));
            _levelDirty = true; Redraw(); ShowLevelState();
        }
        foreach (var n in new[] { x, y, z, yaw }) n.LostFocus += (_, _) => Edited();
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*") };
        foreach (var (n, col, ax) in new[] { (x, 0, "X"), (y, 2, "Y"), (z, 4, "Z") })
        {
            var wrap = new DockPanel { Children = { new TextBlock { Text = ax, FontSize = 10, Foreground = Brush.Parse("#6F6350"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 5, 0), [DockPanel.DockProperty] = Dock.Left }, n } };
            Grid.SetColumn(wrap, col); g.Children.Add(wrap);
        }
        _props.Children.Add(Lab("Position (cm)", 10)); _props.Children.Add(g);
        _props.Children.Add(Lab("Facing (°)", 10)); _props.Children.Add(yaw);
        var ground = Sbtn("Onto the ground"); ToolTip.SetTip(ground, "Stand it on the terrain under it");
        ground.Click += (_, _) =>
        {
            if (pa is null || TerrainHeight((float)Num0(pa[0]), (float)Num0(pa[2])) is not { } h) { Toast("there is no terrain under it"); return; }
            Remember(); SetSpawn(new Vector3((float)Num0(pa[0]), h + 8, (float)Num0(pa[2]))); _levelDirty = true; Redraw(); ShowProps(); ShowLevelState();
        };
        var frame = Sbtn("Frame"); frame.Click += (_, _) =>
        {
            if (sp["pos"] is JsonArray { Count: 3 } p) { var c = new Vector3((float)Num0(p[0]), (float)Num0(p[1]), (float)Num0(p[2])); _lView.FrameBounds(c - new Vector3(150), c + new Vector3(150)); }
        };
        var del = Sbtn("Delete"); del.Click += (_, _) => DeleteRow("spawn", null);
        _props.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 14, 0, 0), Children = { ground, frame, del } });
    }

    void Redraw()
    {
        var items = _level.Select(x => x.P).ToList();
        if (_terrain is not null) items.Insert(0, new Placed { Key = "terrain:" + _terrainGen, Label = "terrain", Fixed = true, Raw = true });
        items.Add(new Placed { Key = OverlayKey, Label = "overlay", Fixed = true, Raw = true });
        items.Add(new Placed { Key = RingKey2, Label = "ring", Fixed = true, Raw = true });
        if (SpawnPlaced() is { } sp) items.Add(sp);
        if (_ghost is not null) items.Add(_ghost.P);
        var also = _multi.Select(x => x.P).ToList();
        if (_selWhole == "spawn" && _spawnPlaced is not null) also.Add(_spawnPlaced);
        _lView.SetItems(items, _sel?.P, also);
        UpdateGizmo();
    }

    void FrameScene()
    {
        if (_level.Count == 0)
        {
            if (_terrain is not null && _lView.Info("terrain:" + _terrainGen) is { } tm) { _lView.FrameBounds(tm.Min, tm.Max); return; }
            _lView.FrameBounds(new Vector3(-800, 0, -800), new Vector3(800, 300, 800));
            return;
        }
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        foreach (var it in _level)
        {
            if (_lView.Info(it.P.Key) is not { } m) continue;
            var (a, b) = it.P.WorldBox(m);
            min = Vector3.Min(min, a); max = Vector3.Max(max, b);
        }
        if (min.X > max.X) return;
        _lView.FrameBounds(min, max);
    }

    void FrameOn(LevelItem? it)
    {
        if (it is null || _lView.Info(it.P.Key) is not { } m) return;
        var (a, b) = it.P.WorldBox(m);
        _lView.FrameBounds(a, b);
    }

    // ── undo / redo: whole-level snapshots (levels are small) ───────────────────────────────

    string Snapshot() => LevelJson().ToJsonString();

    void Remember() { _undo.Push(Snapshot()); _redo.Clear(); }

    void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(Snapshot());
        _ = RestoreAsync(_undo.Pop());
    }

    void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(Snapshot());
        _ = RestoreAsync(_redo.Pop());
    }

    async Task RestoreAsync(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is JsonObject o) await LoadLevelJson(o, keepName: true);
            _levelDirty = true;
            ShowLevelState();
        }
        catch (Exception e) { App.Log("restore", e); }
    }

    // ── new / open / save ───────────────────────────────────────────────────────────────────

    JsonObject LevelJson()
    {
        var items = new JsonArray();
        foreach (var it in _level)
            items.Add(new JsonObject
            {
                ["scene"] = it.Scene, ["archive"] = it.Archive, ["file"] = it.File, ["vertex"] = it.Vertex, ["index"] = it.Index,
                ["entity"] = it.Entity.Length > 0 ? it.Entity : null,
                ["matrix"] = it.P.Basis is { } b ? new JsonArray(Placed.ToColumnMajor(b).Select(x => (JsonNode?)Math.Round(x, 6)).ToArray()) : null,
                ["label"] = it.P.Label,
                ["pos"] = new JsonArray(Math.Round(it.P.Pos.X, 2), Math.Round(it.P.Pos.Y, 2), Math.Round(it.P.Pos.Z, 2)),
                ["rot_y"] = Math.Round(it.P.RotY, 2), ["scale"] = Math.Round(it.P.Scale, 4),
                ["py"] = it.Py?.DeepClone(),
                ["breakable"] = it.Breakable.Length > 0 ? it.Breakable : null,
                ["loot"] = it.Breakable.Length > 0 ? new JsonObject(it.Loot.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))) : null,
                ["enemy"] = it.Enemy.Length > 0 ? it.Enemy : null,
            });
        return new JsonObject
        {
            ["format"] = 2, ["name"] = _levelName, ["items"] = items,
            ["terrain"] = _terrain?.DeepClone(), ["spawn"] = _spawn?.DeepClone(),
            ["zones"] = _zones?.DeepClone(),
        };
    }

    async Task LoadLevelJson(JsonObject o, bool keepName = false)
    {
        if (!keepName) _levelName = Str(o, "name");
        _level.Clear();
        _sel = null;
        _terrain = o["terrain"]?.DeepClone() as JsonObject;
        _spawn = o["spawn"]?.DeepClone() as JsonObject;
        _zones = o["zones"]?.DeepClone() as JsonArray;
        _multi.Clear();
        RebuildTerrain();
        SyncBar();
        // no terrain: the grid under the pieces, else at 0
        if (_terrain is null)
            _lView.GridCenter = o["items"] is JsonArray { Count: > 0 } its && its.OfType<JsonObject>().Select(j => j["pos"] as JsonArray).Where(a => a is { Count: 3 }).ToList() is { Count: > 0 } ps
                ? new Vector2((float)ps.Average(a => Num0(a![0])), (float)ps.Average(a => Num0(a![2])))
                : Vector2.Zero;
        foreach (var n in o["items"] as JsonArray ?? [])
        {
            if (n is not JsonObject j) continue;
            var pos = j["pos"] as JsonArray;
            var mesh = new JsonObject { ["file"] = Str(j, "file"), ["vertex"] = j["vertex"]?.GetValue<int>() ?? 0, ["index"] = j["index"]?.GetValue<int>() ?? 0 };
            var it = new LevelItem
            {
                Scene = Str(j, "scene"), Archive = Str(j, "archive"), File = Str(j, "file"),
                Vertex = j["vertex"]?.GetValue<int>() ?? 0, Index = j["index"]?.GetValue<int>() ?? 0, Mesh = mesh,
                P = new Placed
                {
                    Label = Str(j, "label"),
                    Pos = pos is { Count: 3 } ? new Vector3((float)Num0(pos[0]), (float)Num0(pos[1]), (float)Num0(pos[2])) : Vector3.Zero,
                    RotY = (float)(Num0(j["rot_y"])), Scale = (float)(Num0(j["scale"], 1)),
                },
            };
            it.Entity = Str(j, "entity");
            it.Py = j["py"]?.DeepClone() as JsonObject;
            it.Breakable = Str(j, "breakable");
            it.Loot = MiniNinjas.Studio.IO.Breakables.LootOf(j["loot"]);
            it.Enemy = Str(j, "enemy");
            if (it.Breakable.Length > 0 && it.Entity.Length == 0) it.P.Key = "brk:" + it.Breakable;
            it.P.Key = it.Enemy.Length > 0 ? "enemy:" + it.Enemy : it.Entity.Length > 0 ? "entity:" + it.Entity : MeshKey(it.Scene, it.Archive, mesh);
            if (j["matrix"] is JsonArray ba && ba.Count == 9)
                it.P.Basis = Placed.FromColumnMajor([.. ba.Select(x => (float)(Num0(x)))]);
            else if (it.Entity.Length > 0)
                it.P.AssetBasis = EntityBasis(it.Entity);
            _level.Add(it);
        }
        RefreshTree();
        Redraw();
        ShowProps();
        // the meshes, off the UI thread, one by one (the scene fills in as they arrive)
        int missing = 0;
        foreach (var g in _level.GroupBy(x => x.P.Key).ToList())
        {
            var f = g.First();
            var got = f.Enemy.Length > 0
                ? await LoadParts(_lView, f.P.Key, () => EnemyParts(f.Enemy, f.Entity.Length > 0 ? f.Entity : null))
                : f.Entity.Length > 0
                ? await LoadParts(_lView, f.P.Key, () => _api.EnsureEntity(f.Entity) ? _api.EntityParts(f.Entity) : null)
                : f.Breakable.Length > 0 ? await BreakableMesh(f.Breakable)
                : await LoadMesh(_lView, f.Scene, f.Archive, f.Mesh);
            if (got is null) missing += g.Count();
            _lView.Refresh();
        }
        if (missing > 0) Toast($"{missing} piece(s) could not be shown — their props are not in this game's catalogue.");
    }

    void NewLevelDialog()
    {
        var name = Inp("my_level");
        var note = Hint("Letters, digits, _ and - only. The level goes into the open project (a new one if none is open).");
        var create = new Button { Content = "Create" }; create.Classes.Add("primary");
        var cancel = new Button { Content = "Cancel" }; cancel.Classes.Add("sbtn");
        cancel.Click += (_, _) => CloseDialog();
        create.Click += (_, _) =>
        {
            var n = (name.Text ?? "").Trim();
            if (n.Length == 0 || n.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '-'))) { SetHint(note, "Use letters, digits, _ and - only.", "bad"); return; }
            if (_projLevels.Any(d => string.Equals(Str(d, "name"), n, StringComparison.OrdinalIgnoreCase))) { SetHint(note, "This project already has a level of that name.", "bad"); return; }
            NewLevel(n);
            CloseDialog();
            Toast($"Level '{n}' started — pick a piece on the left and click the ground.");
        };
        var box = new Border
        {
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "New level", FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 16) },
                    Lab("Name"), name, WithTop(note, 8),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0), Children = { cancel, create } },
                },
            },
        };
        box.Classes.Add("dialog");
        ShowDialog(box);
        name.Focus();
    }

    async Task OpenAndMaybeSave(string file)
    {
        if (!await OpenProject(file)) return;
        // --scene NAME [--build-scratch DIR]: that level of the project opened (its meshes given time to
        // arrive -- the build needs their boxes) and built into a scratch folder
        if (Program.Arg("--scene") is { } scn && _projLevels.FindIndex(l => Str(l, "name") == scn) is var si && si >= 0)
        {
            await SwitchLevel(si);
            await Task.Delay(8000);
            if (Program.Arg("--build-scratch") is { } bd) await BuildScratch(bd);
        }
        // --level-mod <zip> [--bake]: the project's levels exported as a mod (baked first), a log beside it, then closed
        if (Program.Arg("--level-mod") is { } lm)
        {
            var note = new List<string>();
            try
            {
                ShowMode("mod");
                // --unbake NAME: that level shipped as source only
                if (Program.Arg("--unbake") is { } ub && _projLevels.FindIndex(l => Str(l, "name") == ub) is var ui && ui >= 0) _projLevels[ui]["ship_source_only"] = true;
                await ExportMod(lm);
                note.Add("export: " + _modResult.Text);
            }
            catch (Exception e) { note.Add("FAILED: " + e); }
            File.WriteAllLines(lm + ".log", note);
            Close();
            return;
        }
        if (Program.SaveProjectTo is not { } to) return;
        await Task.Delay(3000);                            // the props' meshes in, so moved boxes are real
        // --nudge: move the first prop 100 cm along X first, to check a moved prop saves right
        if (Environment.GetCommandLineArgs().Contains("--nudge") && _level.Count > 0) { _level[0].P.Pos += new Vector3(100, 0, 0); _levelDirty = true; }
        _projPath = to;
        await SaveProject();
    }

    /// <summary>--build-scratch &lt;dir&gt;: the open level built straight into a scratch folder (never the game's).</summary>
    async Task BuildScratch(string bdir)
    {
                StashCurrent();
                var playDir = MiniNinjas.Studio.IO.LevelBuild.PlayDir(Api.AppDir, _api.GamePath());
                var baseZip = MiniNinjas.Studio.IO.LevelBuild.FindBase(playDir ?? "") ?? MiniNinjas.Studio.IO.LevelBuild.FindBase(_api.GamePath());
                var lvj = LevelJson(); AnnotatePlacement(lvj);
                var shippedL = MiniNinjas.Studio.IO.PlaceAsset.ShippedLevels(_api.GamePath(), playDir);
                var outZip = Path.Combine(bdir, "S01", "scratch.zip"); Directory.CreateDirectory(Path.GetDirectoryName(outZip)!);
                try
                {
                    var bsteps = await Task.Run(() => MiniNinjas.Studio.IO.LevelBuild.Build(baseZip!, outZip, "S01", "scratch", lvj, MiniNinjas.Studio.IO.LevelBuild.TemplateSpawnIdx(baseZip!), Path.Combine(Api.AppDir, "game assets"), shippedL));
                    App.Log("build-scratch", new Exception(string.Join(" | ", bsteps)));
                }
                catch (Exception e) { App.Log("build-scratch FAILED", e); }
                }

    /// <summary>--new-level NAME [--palette N] [--sculpt-test] [--multi-test]: render checks of the editor's tools.</summary>
    async Task TestNewLevel(string name)
    {
        NewLevel(name);
        await Task.Delay(1500);
        if (int.TryParse(Program.Arg("--palette"), out int pi)) { for (int w = 0; w < 300 && _palShown.Count <= pi; w++) await Task.Delay(100); _pickOverride = pi; await StartPlacingSafe(); for (int w = 0; w < 300 && _ghost is null; w++) await Task.Delay(100); if (Program.Has("--drop") && _ghost is not null && _spawn?["pos"] is JsonArray { Count: 3 } sp)
            {
                for (int k = 0; k < 3; k++)
                {
                    var it = _ghost.Copy(); it.P.Ghost = false;
                    float x = (float)Num0(sp[0]) + 300 + k * 250, z = (float)Num0(sp[2]) - 200;
                    it.P.Pos = new Vector3(x, TerrainHeight(x, z) ?? 0, z);
                    _level.Add(it);
                }
                StopPlacing(); Changed(_level[0]);
            } }
        if (Program.Has("--sculpt-test") && _terrain is not null && _spawn?["pos"] is JsonArray { Count: 3 } at)
        {
            SetTool("sculpt");
            var c = new Vector3((float)Num0(at[0]) - 900, 0, (float)Num0(at[2]) - 900);
            for (int k = 0; k < 14; k++) Dab(c + new Vector3(k * 40, 0, 0), KeyModifiers.None);
            for (int k = 0; k < 8; k++) Dab(c + new Vector3(1400, 0, 300), KeyModifiers.Shift);
            _brushBelow = true;
            for (int k = 0; k < 8; k++) Dab(c + new Vector3(1400, 0, 300), KeyModifiers.Shift);
            UpdateSculptInfo();
        }
        // --place-ids a,b,...: those library props dropped in a row beside the spawn, turned 30° each
        if (Program.Arg("--place-ids") is { } ids && _spawn?["pos"] is JsonArray { Count: 3 } sp0)
        {
            int k = 0;
            foreach (var id in ids.Split(','))
            {
                if (await LoadParts(_lView, "entity:" + id, () => _api.EntityParts(id)) is null) continue;
                float x = (float)Num0(sp0[0]) + 600 + k * 900, z = (float)Num0(sp0[2]) - 700;
                _level.Add(new LevelItem { Entity = id, P = new Placed { Key = "entity:" + id, Label = id, AssetBasis = EntityBasis(id), RotY = 30 * k, Pos = new Vector3(x, TerrainHeight(x, z) ?? 0, z) } });
                k++;
            }
            Changed(null);
        }
        if (Program.Arg("--tool") is { } tool) SetTool(tool);
        // --sim-select: a box over everything, then an arrow drag, then a click -- through the handlers
        if (Program.Has("--sim-select") && _level.Count >= 2)
        {
            FrameScene(); await Task.Delay(400);
            var b = new Rect(_lView.Bounds.Size);
            OnScenePressed(new Point(8, 8), KeyModifiers.None);
            OnSceneDragged(new Point(b.Width / 2, b.Height / 2));
            OnSceneDragged(new Point(b.Width - 8, b.Height - 8));
            OnSceneReleased(new Point(b.Width - 8, b.Height - 8));
            int boxed = AllSelected().Count();
            var before = _level.Select(x => x.P.Pos).ToList();
            string moved = "no gizmo";
            await Task.Delay(300);
            if (_lView.GizmoAt is { } gc && _lView.ToScreen(_lView.GizmoEnd(0)) is { } xe && _lView.ToScreen(gc) is { } go)
            {
                var grab = new Point((go.X + xe.X) / 2, (go.Y + xe.Y) / 2);
                OnScenePressed(grab, KeyModifiers.None);
                var dir = new Point(xe.X - go.X, xe.Y - go.Y); double l = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
                var to = new Point(grab.X + dir.X / l * 80, grab.Y + dir.Y / l * 80);
                OnSceneDragged(to); OnSceneReleased(to);
                moved = string.Join("; ", _level.Select((x, i) => $"Δ {x.P.Pos.X - before[i].X:0.#},{x.P.Pos.Y - before[i].Y:0.#},{x.P.Pos.Z - before[i].Z:0.#}"));
            }
            await Task.Delay(200);
            var one = _lView.Info(_level[0].P.Key) is { } m0 ? _level[0].P.WorldBox(m0) : default;
            if (_lView.ToScreen((one.Min + one.Max) / 2) is { } c1) { OnScenePressed(c1, KeyModifiers.None); OnSceneReleased(c1); }
            App.Log("sim-select", new Exception($"box selected {boxed} of {_level.Count}; arrow-drag X 80px: {moved}; click then selects {AllSelected().Count()} ({_sel?.P.Label})"));
            await Task.Delay(200);
            Select(_level[0]);
        }
        if (Program.Has("--select-first") && _level.Count > 0) Select(_level[0]);
        // --sim-sculpt: three strokes through the editor's OWN pointer handlers (a ray from the
        // viewport onto the terrain surface, exactly as a mouse drag goes) -- no real input
        if (Program.Has("--sim-sculpt") && _terrain is not null && _spawn?["pos"] is JsonArray { Count: 3 } ss)
        {
            SetTool("sculpt");
            var mid = new Vector3((float)Num0(ss[0]) - 1200, TerrainHeight((float)Num0(ss[0]) - 1200, (float)Num0(ss[2]) - 900) ?? 0, (float)Num0(ss[2]) - 900);
            if (_lView.ToScreen(mid) is { } c)
                for (int pass = 0; pass < 3; pass++)
                {
                    OnScenePressed(new Point(c.X - 60, c.Y), KeyModifiers.None);
                    for (int i = 0; i <= 30; i++) OnSceneDragged(new Point(c.X - 60 + i * 4, c.Y - 15 * Math.Sin(i / 5.0)));
                    OnSceneReleased(c);
                }
            App.Log("sim-sculpt", new Exception($"heights now {MiniNinjas.Studio.IO.PyStudio.Grid(_terrain).H.Min():0}..{MiniNinjas.Studio.IO.PyStudio.Grid(_terrain).H.Max():0}, undo {_undo.Count}"));
        }
        // --sim-tools: every ground tool through the editor's own pointer handlers (no real input):
        // a held sculpt stroke (the 55 ms timer keeps raising), a painted stroke, a path, a pool,
        // grass and a zone, all around the spawn
        if (Program.Has("--sim-tools") && _terrain is not null && _spawn?["pos"] is JsonArray { Count: 3 } st)
        {
            float sx = (float)Num0(st[0]), sz = (float)Num0(st[2]);
            Point? Scr(float dx, float dz) => _lView.ToScreen(new Vector3(sx + dx, TerrainHeight(sx + dx, sz + dz) ?? 0, sz + dz));
            async Task Stroke(float dx0, float dz0, float dx1, float dz1, KeyModifiers m, int holdMs)
            {
                if (Scr(dx0, dz0) is not { } a) return;
                OnScenePressed(a, m);
                for (int i = 1; i <= 10; i++) { if (Scr(dx0 + (dx1 - dx0) * i / 10, dz0 + (dz1 - dz0) * i / 10) is { } q) OnSceneDragged(q); await Task.Delay(holdMs / 10); }
                OnSceneReleased(a);
            }
            async Task Clicks(params (float, float)[] pts)
            {
                foreach (var (dx, dz) in pts) if (Scr(dx, dz) is { } q) { OnScenePressed(q, KeyModifiers.None); OnSceneReleased(q); await Task.Delay(30); }
            }
            SetTool("select"); SetTool("sculpt");
            await Stroke(-1500, -1200, -900, -1200, KeyModifiers.None, 900);
            var hs = MiniNinjas.Studio.IO.PyStudio.Grid(_terrain).H;
            App.Log("sim-tools", new Exception($"sculpt heights {hs.Min():0}..{hs.Max():0}"));
            SetTool("paint");
            if (GroundCat().FirstOrDefault(g => g.Name.Contains("Dirt")) is { } dirt)
            {
                var layers = Arr(_terrain, "layers"); int side = MiniNinjas.Studio.IO.PyStudio.Grid(_terrain).Cells + 1;
                layers.Add(new JsonObject { ["name"] = dirt.Name, ["source"] = SourceOf(dirt), ["tint"] = null, ["uv"] = null, ["alphas"] = new JsonArray(Enumerable.Repeat(0, side * side).Select(_ => (JsonNode?)0).ToArray()) });
                _layerSel = layers.Count - 1;
            }
            await Stroke(-300, 600, 900, 600, KeyModifiers.None, 600);
            SetTool("path"); await Clicks((-2100, -1300), (-1200, -1150), (-300, -800), (600, 200), (1200, -200));
            SetTool("water"); await Clicks((1500, 900), (2300, 900), (2400, 1700), (1600, 1800));
            SetTool("grass"); await Stroke(-1800, 600, -1000, 1200, KeyModifiers.None, 400);
            SetTool("zone"); await Clicks((300, -1500), (900, -1500), (700, -900));
            App.Log("sim-tools", new Exception($"layers {(_terrain["layers"] as JsonArray)?.Count}, paths {(_terrain["paths"] as JsonArray)?.Count}, water {(_terrain["water"] as JsonArray)?.Count}, grass {(_terrain["grass"] as JsonArray)?.Count}, zones {_zones?.Count}, undo {_undo.Count}"));
            // --sim-resize: click the path's FIRST point, then the ground (the new point must go in
            // front); then the terrain ×2 -- the hill must stay where it was in the world
            if (Program.Has("--sim-resize") && CurPath() is { } pth)
            {
                SetTool("select"); SetTool("path");
                var first = Pts(pth)[0];
                int before = Pts(pth).Count;
                if (_lView.ToScreen(PointWorld(first)) is { } fp) { OnScenePressed(fp, KeyModifiers.None); OnSceneReleased(fp); }
                await Clicks((-2500, -1800));
                var now = Pts(pth);
                App.Log("sim-resize", new Exception($"path {before} -> {now.Count} points; new first ({now[0].X:0},{now[0].Y:0}) old first now #{now.FindIndex(q => q == first)}"));
                float hx = sx - 1200, hz = sz - 1200;
                var h0 = TerrainHeight(hx, hz);
                int g0 = (_terrain["grass"] as JsonArray)?.OfType<JsonObject>().Sum(g => (g["cells"] as JsonArray)?.Count ?? 0) ?? 0;
                ResizeTerrain(Num0(_terrain["w"]) * 2, Num0(_terrain["d"]) * 2, null);
                var h1 = TerrainHeight(hx, hz);
                int g1 = (_terrain["grass"] as JsonArray)?.OfType<JsonObject>().Sum(g => (g["cells"] as JsonArray)?.Count ?? 0) ?? 0;
                App.Log("sim-resize", new Exception($"size {Num0(_terrain["w"])}x{Num0(_terrain["d"])} cells {Num0(_terrain["cells"])}; hill height {h0:0.0} -> {h1:0.0}; grass cells {g0} -> {g1}; edge {TerrainHeight(sx + 4000, sz + 4000):0.0}"));
                FrameScene();
            }
            // --sim-expand: grow 20 m keeping the −X −Z corner put -- every existing corner must be untouched
            if (Program.Has("--sim-expand"))
            {
                var probes = new List<(float X, float Z)>();
                for (int i = 0; i < 40; i++) probes.Add((sx - 2400 + (i * 397) % 2300, sz - 2400 + (i * 251) % 2300));
                var before = probes.Select(q => TerrainHeight(q.X, q.Z)).ToList();
                int g0 = (_terrain["grass"] as JsonArray)?.OfType<JsonObject>().Sum(g => (g["cells"] as JsonArray)?.Count ?? 0) ?? 0;
                double a0 = (_terrain["layers"] as JsonArray)?.OfType<JsonObject>().Sum(l => (l["alphas"] as JsonArray)?.Sum(v => Num0(v)) ?? 0) ?? 0;
                var p0 = (JsonArray)_terrain["pos"]!.DeepClone();
                _anchorX = -1; _anchorZ = -1; _expandM = 20;
                ExpandTerrain(+1);
                var after = probes.Select(q => TerrainHeight(q.X, q.Z)).ToList();
                double worst = before.Zip(after).Max(t => Math.Abs((t.First ?? 0) - (t.Second ?? 0)));
                int g1 = (_terrain["grass"] as JsonArray)?.OfType<JsonObject>().Sum(g => (g["cells"] as JsonArray)?.Count ?? 0) ?? 0;
                double a1 = (_terrain["layers"] as JsonArray)?.OfType<JsonObject>().Sum(l => (l["alphas"] as JsonArray)?.Sum(v => Num0(v)) ?? 0) ?? 0;
                App.Log("sim-expand", new Exception($"size {Num0(_terrain["w"])}x{Num0(_terrain["d"])} cells {Num0(_terrain["cells"])}; pos {p0.ToJsonString()} -> {_terrain["pos"]!.ToJsonString()}; worst height change at 40 probes {worst:0.###}; grass {g0}->{g1}; paint sum {a0}->{a1}"));
                FrameScene();
            }
            if (Program.Arg("--build-scratch") is { } bdir) await BuildScratch(bdir);
            // the fly camera: W held for a second through the key handler -- the spawn should slide on screen smoothly
            if (Program.Has("--sim-fly"))
            {
                var spot = new Vector3(sx, (float)Num0(st[1]), sz);
                var before = _lView.ToScreen(spot);
                _lView.FlyKey(Key.W, true);
                var trail = new List<string>();
                for (int i = 0; i < 10; i++) { await Task.Delay(100); trail.Add(_lView.ToScreen(spot) is { } q ? $"{q.Y:0}" : "-"); }
                _lView.FlyKey(Key.W, false);
                App.Log("sim-fly", new Exception($"spawn y on screen {before?.Y:0} -> {string.Join(" ", trail)}"));
            }
            SetTool("select");
            if (Program.Arg("--tool") is { } t2 && t2 != "select") SetTool(t2);
            if (Scr(0, 0) is { } mid) { _brushAt = _lView.Ground(mid); RefreshRing(); }
        }
        // --sim-delete: press on the middle piece where it shows on screen, then Delete
        if (Program.Has("--sim-delete") && _level.Count >= 3)
        {
            Select(null);
            var target = _level[1];
            var box = _lView.Info(target.P.Key) is { } inf ? target.P.WorldBox(inf) : (target.P.Pos, target.P.Pos);
            var scr = _lView.ToScreen((box.Item1 + box.Item2) / 2);
            if (scr is { } pt) { OnScenePressed(pt, KeyModifiers.None); OnSceneReleased(pt); }
            string picked = _sel == target ? "the middle barrel" : _sel is null ? "nothing" : "a different piece";
            DeleteSelection();
            App.Log("sim-delete", new Exception($"press picked {picked}; {_level.Count} piece(s) left, middle one gone: {!_level.Contains(target)}"));
        }
        // --sim-backspace: Backspace through the real key handler -- typed into a text box it deletes nothing,
        // on the scene it deletes the selection (two pieces)
        if (Program.Has("--sim-backspace") && _level.Count >= 3)
        {
            int n0 = _level.Count;
            Select(_level[0]); ToggleMulti(_level[1]);
            int sel = AllSelected().Count();
            OnLevelKey(this, new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Back, Source = new TextBox() });
            int n1 = _level.Count;
            OnLevelKey(this, new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Back, Source = this });
            App.Log("sim-backspace", new Exception($"pieces {n0}, selected {sel}; Backspace in a text box -> {n1} left; Backspace on the scene -> {_level.Count} left"));
        }
        // --sim-rotate: R through the key handler, then the rings dragged round through the mouse handlers --
        // the green one forward then back past the start, the red one (a tilt), then Shift+R, then R again
        if (Program.Has("--sim-rotate") && _level.Count >= 1)
        {
            var it = _level[0];
            Select(it);
            Redraw();
            if (_lView.GizmoAt is { } fc) _lView.FrameBounds(fc - new Vector3(_lView.GizmoLen), fc + new Vector3(_lView.GizmoLen));   // close up, the whole gizmo in view
            await Task.Delay(300);
            var log = new List<string>();
            KeyEventArgs K(KeyModifiers mods) => new() { RoutedEvent = KeyDownEvent, Key = Key.R, KeyModifiers = mods, Source = this };
            OnLevelKey(this, K(KeyModifiers.None));
            log.Add($"R -> rotate tool {_gizmoRing}, tilt rings {_lView.GizmoTilt}");
            await Task.Delay(200);
            var info = _lView.Info(it.P.Key)!;
            Vector3 Centre() { var (lo, hi) = it.P.WorldBox(info); return (lo + hi) / 2; }
            Matrix4x4 Lin() { var m = it.P.Model(info); m.M41 = m.M42 = m.M43 = 0; return m; }
            var c0 = Centre(); float len0 = _lView.GizmoLen;
            // drag one ring from angle a0 by `by` degrees in `steps` steps; what turned, and the ring's size on the way
            string Drag(int ring, float a0, float by, int steps = 8)
            {
                var gc = _lView.GizmoAt!.Value;
                var lin0 = Lin();
                Point? At(float deg) => _lView.ToScreen(gc + _lView.RingOffset(ring, deg * MathF.PI / 180f));
                if (At(a0) is not { } p0) return "ring point behind the eye";
                int hit = _lView.GizmoAxisAt(p0);
                OnScenePressed(p0, KeyModifiers.None);
                var sizes = new List<float>();
                for (int s = 1; s <= steps; s++)
                {
                    if (At(a0 + by * s / steps) is { } q) OnSceneDragged(q);
                    sizes.Add(_lView.GizmoLen);
                }
                var end = At(a0 + by) ?? p0;
                OnSceneReleased(end);
                Matrix4x4.Invert(lin0, out var inv);
                var rel = inv * Lin();                                          // the turn that was applied (rotation after)
                double ang = Math.Acos(Math.Clamp((rel.M11 + rel.M22 + rel.M33 - 1) / 2, -1, 1)) * 180 / Math.PI;
                var ax = new Vector3(rel.M23 - rel.M32, rel.M31 - rel.M13, rel.M12 - rel.M21);
                ax = ax.LengthSquared() > 1e-10f ? Vector3.Normalize(ax) : Vector3.Zero;
                return $"ring {ring} (hit {hit}, {(_ringFlat ? "edge-on/tangent" : "round")}) dragged {by:+0;-0}° -> turned {ang:0.0}° about ({ax.X:0.##},{ax.Y:0.##},{ax.Z:0.##}), RotY {it.P.RotY:0.#}, "
                     + $"size during {sizes.Min():0.#}..{sizes.Max():0.#}, after {_lView.GizmoLen:0.#}, centre moved {(Centre() - c0).Length():0.##}";
            }
            log.Add($"start: RotY {it.P.RotY:0.#}, size {len0:0.#}");
            {
                // does the ray through a ring point's screen spot pass through that point?
                var gc = _lView.GizmoAt!.Value; var rays = new List<string>();
                foreach (int ring in _lView.Rings)
                {
                    double worstLine = 0, worstHit = 0; float dmin = 1;
                    var ax = SceneView.RingAxis(ring);
                    for (int k = 0; k < 12; k++)
                    {
                        var w = gc + _lView.RingOffset(ring, k * 30 * MathF.PI / 180);
                        if (_lView.ToScreen(w) is not { } q) continue;
                        var (o, d) = _lView.Ray(q);
                        worstLine = Math.Max(worstLine, Vector3.Cross(w - o, d).Length());
                        var hit = o + d * (Vector3.Dot(gc - o, ax) / Vector3.Dot(d, ax));
                        worstHit = Math.Max(worstHit, (hit - w).Length());
                        dmin = MathF.Min(dmin, MathF.Abs(Vector3.Dot(d, ax)));
                    }
                    rays.Add($"ring {ring}: ray misses point by ≤{worstLine:0.##}, plane hit off by ≤{worstHit:0.#}, |d·axis| ≥ {dmin:0.###}");
                }
                log.Add(string.Join("; ", rays));
            }
            log.Add(Drag(SceneView.RingY, 30, 60));
            log.Add(Drag(SceneView.RingY, 30, -90));
            if (_lView.GizmoTilt) { log.Add(Drag(SceneView.RingX, 60, 30)); log.Add(Drag(SceneView.RingZ, 30, -45)); }
            var cBefore = Centre();
            OnLevelKey(this, K(KeyModifiers.Shift));
            log.Add($"Shift+R -> RotY {it.P.RotY:0.#}, still rotate tool {_gizmoRing}, centre moved {(Centre() - cBefore).Length():0.##}, size {_lView.GizmoLen:0.#}");
            OnLevelKey(this, K(KeyModifiers.None));
            log.Add($"R again -> rotate tool {_gizmoRing}");
            log.Add($"undo steps {_undo.Count}");
            App.Log("sim-rotate", new Exception(string.Join(" | ", log)));
        }
        if (Program.Has("--multi-test") && _level.Count >= 3) { Select(_level[0]); ToggleMulti(_level[1]); }
        FrameScene();
        // --move-spawn: 500 cm along X, 300 along Z, facing 45° -- to check the spawn is written
        if (Program.Has("--move-spawn") && _spawn?["pos"] is JsonArray { Count: 3 } ms)
            SetSpawn(new Vector3((float)Num0(ms[0]) + 500, (float)Num0(ms[1]), (float)Num0(ms[2]) + 300), 45);
        if (Program.Has("--build-test")) await BuildAndPlay();
    }

    /// <summary>Ctrl+S: save the whole project.</summary>
    void SaveLevel() => _ = SaveProject();

    /// <summary>--level: a throwaway level with a few pieces, so the editor can be checked by rendering it.</summary>
    async void StartTestLevel()
    {
        try
        {
            EnsureLibrary(async () =>
            {
                if (Archives.Count == 0) return;
                NewLevel("_render_check");
                var (scene, archive, _) = Archives[0];
                var ms = MeshesOf(scene, archive).Take(6).ToList();
                for (int i = 0; i < ms.Count; i++)
                {
                    await LoadMesh(_lView, scene, archive, ms[i]);
                    _level.Add(new LevelItem
                    {
                        Scene = scene, Archive = archive, File = Str(ms[i], "file"), Vertex = ms[i]["vertex"]?.GetValue<int>() ?? 0, Index = ms[i]["index"]?.GetValue<int>() ?? 0, Mesh = ms[i],
                        P = new Placed { Key = MeshKey(scene, archive, ms[i]), Label = $"{scene} mesh {i + 1}", Pos = new Vector3((i % 3 - 1) * 350, 0, (i / 3) * 350), RotY = i * 30 },
                    });
                }
                Changed(select: _level.FirstOrDefault());
                FrameScene();
            });
        }
        catch (Exception e) { App.Log("test level", e); }
        await Task.CompletedTask;
    }
}
