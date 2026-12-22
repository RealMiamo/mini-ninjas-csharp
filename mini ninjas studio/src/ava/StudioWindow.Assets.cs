using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The palette's grid of picture tiles, for every tab: the spawn point, terrain, breakables, enemies
/// and every prop of every level of the game (the catalogue this studio builds itself from the game
/// files, CatalogueBuild), each with its picture and its hitbox.
/// </summary>
/// <remarks>
/// (the author 2026-12-04: "an all assets tab that displays all the assets in the game … texture and research
/// on hitbox each"; then "the selector highlights 3 assets at a time … whats the diffrence between all
/// and all assets?") ONE grid for every tab, so All really is everything -- no separate All assets tab,
/// no cap. ~11,700 tiles: the grid is VIRTUALIZED, rows of three, only the rows on screen exist. The
/// list's own row selection is switched off; the tile you click is the one lit.
/// </remarks>
public partial class StudioWindow
{
    ListBox? _assetGrid;
    int? _pickOverride;
    Task? _catalogueBuilding;
    /// <summary>The text of each shown tile, alongside _palShown.</summary>
    List<string> _palText = [];
    /// <summary>The lit tile's pick code (not its position: a refreshed list keeps it lit).</summary>
    int? _pickedCode;
    Border? _pickedTile;

    const int AssetCols = 3;
    static readonly IBrush TileHover = Brush.Parse("#272016"), TilePicked = Brush.Parse("#3A1B12");

    Control AssetGrid()
    {
        _assetGrid = new ListBox();
        _assetGrid.Classes.Add("tiles");
        _assetGrid.Classes.Add("grid");
        _assetGrid.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        ScrollViewer.SetHorizontalScrollBarVisibility(_assetGrid, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _assetGrid.ItemTemplate = new FuncDataTemplate<int>((row, _) => AssetRow(row), supportsRecycling: false);
        // a ListBox item is a whole ROW of three: never select it, the clicked tile is lit instead
        _assetGrid.SelectionChanged += (_, _) => { if (_assetGrid.SelectedIndex >= 0) _assetGrid.SelectedIndex = -1; };
        return _assetGrid;
    }

    /// <summary>The palette shows these tiles (rows[i] is the text of _palShown[i]).</summary>
    void ShowTiles(List<string> rows, int lit = -1)
    {
        _palText = rows;
        if (lit >= 0 && lit < _palShown.Count) _pickedCode = _palShown[lit];
        _pickedTile = null;
        _tiles.Clear(); _palMulti.Clear();
        if (_assetGrid is not null)
            _assetGrid.ItemsSource = Enumerable.Range(0, (_palShown.Count + AssetCols - 1) / AssetCols).ToList();
    }

    void ClearPicked()
    {
        if (_pickedTile is not null) _pickedTile.Background = Brushes.Transparent;
        _pickedTile = null; _pickedCode = null;
    }

    /// <summary>One row of the grid: up to three tiles (positions in _palShown).</summary>
    Control AssetRow(int row)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        for (int c = 0; c < AssetCols; c++)
        {
            int pos = row * AssetCols + c;
            if (pos >= _palShown.Count) break;
            if (PalTile(pos) is { } t) panel.Children.Add(t);
        }
        return panel;
    }

    Control? PalTile(int pos)
    {
        int pick = _palShown[pos];
        string text = pos < _palText.Count ? _palText[pos] : "", tip = text.Trim();
        string? id = null, sub = null, subColour = "#9A8F80";
        string glyph = "■";
        bool foe = pick <= EnemyBase && EnemyBase - pick < Enemies.Kinds.Length;
        bool brk = !foe && pick <= BrkBase && _brkKinds is { } bks && BrkBase - pick < bks.Count;
        if (pick == -1) { glyph = "☗"; text = "Spawn point"; sub = "player start"; }
        else if (pick == -2) { glyph = "▦"; text = "Terrain"; sub = "50 × 50 m"; }
        else if (foe) { var k = Enemies.Kinds[EnemyBase - pick]; id = EnemyBody(k.Key); glyph = "⚔"; text = k.Label; sub = "enemy"; subColour = "#D88A7A"; }
        else if (brk) { id = _brkKinds![BrkBase - pick].Asset; glyph = "⚱"; sub = "breakable"; subColour = "#C9B26B"; }
        else if (pick >= 0 && pick < _palNamed.Count)
        {
            var e = _palNamed[pick];
            id = Str(e, "id"); text = Str(e, "name");
            string hit = Str(e, "hit");
            (sub, subColour) = e["character"] is not null ? ("character", "#C98F6B")
                : e["helper"] is { } hk ? (hk.ToString() switch { "invisible collision" => "invisible wall", var s => s }, "#7FA8D8") : HitLabel(hit);
            tip = e["character"] is not null ? $"{text}\nA character's body: place enemies from the Enemies tab (a body as scenery crashes the game)."
                : e["helper"] is { } hk2 ? $"{text}\nAn invisible {hk2} the game uses (not drawn). {HitTip(hit)}" : $"{text}\n{HitTip(hit)}";
        }
        else return null;

        var img = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(2) };
        var pic = new Border
        {
            Height = 58, CornerRadius = new CornerRadius(6), ClipToBounds = true, Background = Brush.Parse("#15120D"),
            Child = new Grid { Children = { new TextBlock { Text = glyph, FontSize = 20, Foreground = Brush.Parse("#6F6350"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, img } },
        };
        if (id is not null) _ = LoadThumb(id, img);
        var body = new StackPanel
        {
            Children =
            {
                pic,
                new TextBlock { Text = text.Replace('_', ' '), FontSize = 10, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 3, 0, 0), Height = 26, LineHeight = 13 },
                new TextBlock { Text = sub ?? "", FontSize = 9, Foreground = Brush.Parse(subColour), TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 0, 0, 2) },
            },
        };
        var tile = new Border
        {
            Width = 70, Padding = new Thickness(2), CornerRadius = new CornerRadius(6), Child = body,
            Background = pick == _pickedCode ? TilePicked : Brushes.Transparent,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        if (pick == _pickedCode) _pickedTile = tile;
        ToolTip.SetTip(tile, tip);
        _tiles[pos] = tile;
        if (_palMulti.Contains(pos)) tile.Background = TilePicked;
        tile.PointerEntered += (_, _) => { if (tile != _pickedTile && !_palMulti.Contains(pos)) tile.Background = TileHover; };
        tile.PointerExited += (_, _) => { if (tile != _pickedTile && !_palMulti.Contains(pos)) tile.Background = Brushes.Transparent; };
        int at = pos;
        ExportOnRightClick(tile, () => PaletteItems(at));
        tile.PointerPressed += async (_, e) =>
        {
            // ⚠ only the left button places a prop: the right one is for its menu
            if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) return;
            bool ctrl = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift);
            if (ctrl || shift) { PickTiles(at, shift); return; }
            ClearMulti();
            _palAnchor = at;
            ClearPicked();
            _pickedTile = tile; _pickedCode = pick; tile.Background = TilePicked;
            _pickOverride = at;
            await StartPlacingSafe();
        };
        return tile;
    }

    // ── several tiles at once, to export them ───────────────────────────────────────────────

    readonly Dictionary<int, Border> _tiles = [];
    readonly HashSet<int> _palMulti = [];
    int _palAnchor = -1;

    void ClearMulti()
    {
        foreach (var p in _palMulti) if (_tiles.TryGetValue(p, out var t)) t.Background = Brushes.Transparent;
        if (_palMulti.Count > 0) SetHint(_palState, "", "");
        _palMulti.Clear();
    }

    /// <summary>Ctrl puts a tile in or takes it out, Shift takes everything from the last one to here.</summary>
    void PickTiles(int at, bool range)
    {
        if (_ghost is not null) StopPlacing();
        if (_palMulti.Count == 0 && _palAnchor >= 0 && AssetIdAt(_palAnchor) is not null) _palMulti.Add(_palAnchor);
        ClearPicked();
        if (range && _palAnchor >= 0) for (int p = Math.Min(at, _palAnchor); p <= Math.Max(at, _palAnchor); p++) { if (AssetIdAt(p) is not null) _palMulti.Add(p); }
        else if (AssetIdAt(at) is not null && !_palMulti.Remove(at)) _palMulti.Add(at);
        if (!range) _palAnchor = at;
        foreach (var (p, t) in _tiles) t.Background = _palMulti.Contains(p) ? TilePicked : Brushes.Transparent;
        SetHint(_palState, _palMulti.Count == 0 ? "" : $"{_palMulti.Count:N0} selected · right-click one to export them as FBX", "ok");
    }

    /// <summary>The asset a tile stands for, or null (the spawn point, the terrain).</summary>
    (string Id, string Name)? AssetIdAt(int pos)
    {
        if (pos < 0 || pos >= _palShown.Count) return null;
        int pick = _palShown[pos];
        if (pick >= 0) return pick < _palNamed.Count ? (Str(_palNamed[pick], "id"), Str(_palNamed[pick], "name")) : null;
        if (pick <= EnemyBase && EnemyBase - pick < Enemies.Kinds.Length) return EnemyBody(Enemies.Kinds[EnemyBase - pick].Key) is { } b ? (b, Enemies.Kinds[EnemyBase - pick].Label) : null;
        if (pick <= BrkBase && _brkKinds is { } k && BrkBase - pick < k.Count) return k[BrkBase - pick].Asset is { } a ? (a, k[BrkBase - pick].Label) : null;
        return null;
    }

    /// <summary>What a right click on a tile exports: every picked tile when it is one of them, else itself.</summary>
    List<ExportItem> PaletteItems(int at)
    {
        var l = new List<ExportItem>();
        var rows = _api.CatalogueRows(); var levels = ModelLevels();
        foreach (var p in _palMulti.Contains(at) ? _palMulti.Order().ToList() : [at])
        {
            if (AssetIdAt(p) is not { } a) continue;
            var (id, name) = a;
            if (rows.FirstOrDefault(r => r.Id == id) is { } e) l.Add(new ExportItem(name, GameModels.LevelOf(levels, e), () => GameModels.Asset(levels, e, 0, name)));
            else l.Add(new ExportItem(name, "", () => _api.EntityParts(id) is { } ep ? GameModels.FromParts(name, ep) : null));
        }
        return l;
    }

    static (string Text, string Colour) HitLabel(string hit) => hit switch
    {
        "mesh" => ("solid", "#8FBF7F"),
        "collision" => ("solid · hitbox", "#8FBF7F"),
        "box" => ("solid · box", "#C9B26B"),
        "none" => ("walk-through", "#9A8F80"),
        _ => ("", "#9A8F80"),
    };

    static string HitTip(string hit) => hit switch
    {
        "mesh" => "Hitbox: its own mesh — you bump into what you see, as in the game.",
        "collision" => "Hitbox: its own collision mesh (a simpler shape the game ships with it).",
        "box" => "Hitbox: none in the game files — the build gives it a box round what you see.",
        "none" => "Walk-through: the game doesn't block characters with it (plants, water, decoration).",
        _ => "Hitbox: unknown (build the asset catalogue).",
    };

    /// <summary>The catalogue and its pictures built from the game folder, in the background, once.</summary>
    void StartCatalogueBuild(bool picturesOnly = false)
    {
        if (_catalogueBuilding is not null) return;
        var game = _api.CleanGame();
        var assets = Path.Combine(Api.AppDir, "game assets");
        if (string.IsNullOrEmpty(game) || !Directory.Exists(Path.Combine(game, "Scenes", "Locations")))
        {
            SetHint(_palState, "Set the game folder in Settings first — the asset catalogue is read from the game's levels.", "warn");
            if (!ArchiveMode) SetHint(_mState, "Set the game folder in Settings first — everything here is read from the game.", "warn");
            return;
        }
        void Both(string t, string kind) { SetHint(_palState, t, kind); if (!ArchiveMode) SetHint(_mState, t, kind); }
        Both(picturesOnly ? "Redrawing the asset pictures (about half a minute, only once)…" : "Building the asset catalogue from the game (about a minute, only once)…", "ok");
        void Say(string s) => Avalonia.Threading.Dispatcher.UIThread.Post(() => Both(s, "ok"));
        _catalogueBuilding = Task.Run(() =>
        {
            try
            {
                var line = picturesOnly ? "" : CatalogueBuild.Run(game, assets, s => Say("Catalogue: " + s));
                Say("Pictures…");
                int drawn = CatalogueBuild.Thumbs(game, assets, s => Say("Catalogue: " + s));
                Api.ForgetCatalogue();
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    lock (_thumbCache) _thumbCache.Clear();
                    if (_levelView is not null) { _palNamed = NamedProps(); FilterPalette(); }
                    NamedRefresh();
                    Toast(picturesOnly ? $"Asset pictures redrawn ({drawn:N0})" : "Asset catalogue built: " + line);
                });
            }
            catch (Exception e)
            {
                App.Log("catalogue build", e);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Both("The asset catalogue could not be built: " + e.Message, "warn"));
            }
            finally { _catalogueBuilding = null; }
        });
    }
}
