using System.Numerics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The Level Editor's tools from the Python editor: the DEFAULT terrain and spawn a new level starts
/// with, the spawn marker, the terrain SCULPT brush, the palette's 3D PREVIEW, and selecting several
/// pieces at once (Shift) so Delete takes them all.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "still missing the default terrain. i also want too be able too view 3d objects
/// before i drop them into the level. i also need too be able too delete entities the same way as the
/// python version.")
/// <list type="bullet">
/// <item>Default terrain/spawn = the Python editor's template scene, the game's
/// <c>Scenes/Locations/TES/test_level.zip.editor.json</c> (every new Python level is cloned from it);
/// the same values are built in for when the game folder is not set.</item>
/// <item>Sculpt = lvlSculptDab: smoothstep falloff, raise / lower / smooth / level, the terrain's
/// own ground (h) as the floor unless "below ground" is ticked; a never-sculpted terrain gets a
/// flat grid at h when the brush is first used (leEnsureHeights).</item>
/// </list>
/// </remarks>
public partial class StudioWindow
{
    // ── default terrain and spawn ───────────────────────────────────────────────────────────

    /// <summary>The template scene's terrain and spawn: the game's test_level sidecar, else the same values built in.</summary>
    (JsonObject Terrain, JsonObject Spawn) DefaultGround()
    {
        try
        {
            var f = Path.Combine(_api.GamePath(), "Scenes", "Locations", "TES", "test_level.zip.editor.json");
            if (File.Exists(f) && JsonNode.Parse(File.ReadAllText(f)) is JsonObject o && o["terrain"] is JsonObject t && o["spawn"] is JsonObject sp)
                return ((JsonObject)t.DeepClone(), (JsonObject)sp.DeepClone());
        }
        catch { }
        return (new JsonObject
        {
            ["prim"] = 14219, ["pos"] = new JsonArray(-11542.3, 2105.1, 1054.37),
            ["matrix"] = new JsonArray(0.0, 0.0, 1.0, 0.0, 1.0, 0.0, 1.0, 0.0, 0.0),
            ["w"] = 5000.0, ["h"] = 40.0, ["d"] = 5000.0,
        }, new JsonObject { ["idx"] = 145185, ["pos"] = new JsonArray(-9937.62, 2153.1, 3233.36), ["yaw"] = 123.4 });
    }

    /// <summary>The terrain's mesh again (after loading, sculpting, adding or deleting it), and the ground under the cursor with it.</summary>
    void RebuildTerrain()
    {
        _grid = null;
        _terrainGen++;
        // ground-grass green, as the game draws it (a white texture times this tint), not plain white
        if (_terrain is not null && PyTerrainMesh(_terrain) is { } tm)
            _lView.AddParts("terrain:" + _terrainGen, [TerrainPart(tm)]);
        if (_terrain is not null)
        {
            var g = PyStudio.Grid(_terrain);
            _lView.GroundY = g.Y + g.H.Min();
            var p = _terrain["pos"] as JsonArray;
            _lView.GridCenter = new Vector2((float)Num0(p?[0]), (float)Num0(p?[2]));
            _lView.HeightAt = TerrainHeight;
        }
        else
        {
            _lView.HeightAt = null;
            _lView.GroundY = _spawn?["pos"] is JsonArray { Count: 3 } sp ? (float)Num0(sp[1]) : 0f;
        }
        RefreshOverlay();
    }

    /// <summary>The terrain surface's height at (x, z) -- bilinear between its corners -- or null off it.</summary>
    float? TerrainHeight(float x, float z)
    {
        if (_terrain is null) return null;
        var (cells, x0, z0, w, d, y0, hs) = _grid ??= PyStudio.Grid(_terrain);
        float fx = (x - x0) / w * cells, fz = (z - z0) / d * cells;
        if (fx < 0 || fz < 0 || fx > cells || fz > cells) return null;
        int ix = Math.Min((int)fx, cells - 1), iz = Math.Min((int)fz, cells - 1), side = cells + 1;
        float tx = fx - ix, tz = fz - iz;
        float a = hs[iz * side + ix], b = hs[iz * side + ix + 1], c = hs[(iz + 1) * side + ix], e = hs[(iz + 1) * side + ix + 1];
        // the surface as it is DRAWN (and built): two flat triangles a cell, split b-c -- not a
        // bilinear blend, which rides up to ~half a cell's slope off it and buried what sat on it
        return y0 + (tx + tz <= 1 ? a + (b - a) * tx + (c - a) * tz : e + (c - e) * (1 - tx) + (b - e) * (1 - tz));
    }

    (int Cells, float X0, float Z0, float W, float D, float Y, float[] H)? _grid;      // cache of the terrain's grid; null = re-read

    void AddDefaultTerrain()
    {
        if (_levelName is null) { Toast("Start or open a level first."); return; }
        if (_terrain is not null) { Toast("This level already has a terrain — select it in the scene tree."); return; }
        Remember();
        _terrain = DefaultGround().Terrain;
        _grid = null;
        RebuildTerrain();
        _selWhole = "terrain"; _sel = null; _multi.Clear();
        Changed(null);
        FrameScene();
        Toast("Terrain added — 50 × 50 m, flat. Sculpt it with ▲.");
    }

    // ── the spawn point ─────────────────────────────────────────────────────────────────────

    const string SpawnKey = "spawn-marker";
    Placed? _spawnPlaced;
    bool _placingSpawn;

    /// <summary>The player-start marker: a post as tall as a ninja with an arrow on the ground the way it faces.</summary>
    void EnsureSpawnMesh() => EnsureSpawnMeshIn(_lView);

    void EnsureSpawnMeshIn(SceneView view)
    {
        if (view.HasMesh(SpawnKey)) return;
        var pos = new List<float>(); var idx = new List<int>();
        void Box(Vector3 a, Vector3 b)
        {
            int o = pos.Count / 3;
            for (int i = 0; i < 8; i++) { pos.Add((i & 1) == 0 ? a.X : b.X); pos.Add((i & 2) == 0 ? a.Y : b.Y); pos.Add((i & 4) == 0 ? a.Z : b.Z); }
            int[] f = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];
            foreach (var k in f) idx.Add(o + k);
        }
        Box(new Vector3(-14, 0, -14), new Vector3(14, 150, 14));            // the post
        Box(new Vector3(-30, 150, -30), new Vector3(30, 175, 30));          // its cap
        int t = pos.Count / 3;                                              // the arrow, flat on the ground, along +Z
        pos.AddRange([-45, 2, 20, 45, 2, 20, 0, 2, 120]);
        idx.AddRange([t, t + 1, t + 2]);
        view.AddMesh(SpawnKey, [.. pos], [.. idx]);
    }

    /// <summary>The marker where the spawn is, turned to its yaw (0° = facing +Z).</summary>
    Placed? SpawnPlaced()
    {
        if (_spawn?["pos"] is not JsonArray { Count: 3 } p) return _spawnPlaced = null;
        EnsureSpawnMesh();
        float yaw = (float)Num0(_spawn["yaw"]);
        _spawnPlaced ??= new Placed { Key = SpawnKey, Label = "Spawn point" };
        _spawnPlaced.Basis = Matrix4x4.CreateRotationY(yaw * MathF.PI / 180f);
        _spawnPlaced.Pos = new Vector3((float)Num0(p[0]), (float)Num0(p[1]), (float)Num0(p[2]));
        return _spawnPlaced;
    }

    void SetSpawn(Vector3 at, double? yaw = null)
    {
        _spawn ??= new JsonObject { ["idx"] = 145185, ["yaw"] = 0.0 };
        _spawn["pos"] = new JsonArray(Math.Round(at.X, 2), Math.Round(at.Y, 2), Math.Round(at.Z, 2));
        if (yaw is { } y) _spawn["yaw"] = Math.Round(((y % 360) + 360) % 360, 1);
    }

    // ── palette pictures ────────────────────────────────────────────────────────────────────

    /// <summary>Decoded small pictures by entity id (null = none for it), shared by every list.</summary>
    static readonly Dictionary<string, Avalonia.Media.Imaging.Bitmap?> _thumbCache = [];

    /// <summary>
    /// The palette's rows with a picture of each prop -- the Python studio's rendered catalogue
    /// image (the author 2026-11-30: "add a display image so i can see the model from the asset before i
    /// click on it. it can be an image display too run better"). A picture is decoded off the UI
    /// thread at 48 px and kept, so scrolling stays smooth; rows without one keep a glyph.
    /// </summary>
    List<Control> PalRows(List<string> rows)
    {
        // TILES, three to a row: a picture over its name -- three times the props on screen that
        // full-width rows showed, and it is the picture you pick by
        var list = new List<Control>(rows.Count);
        bool named = _palSource.SelectedIndex == 0;
        for (int i = 0; i < rows.Count; i++)
        {
            int pick = i < _palShown.Count ? _palShown[i] : 0;
            string text = rows[i];
            string? id = named && pick >= 0 && pick < _palNamed.Count ? Str(_palNamed[pick], "id") : null;
            bool brk = pick <= BrkBase && _brkKinds is { } bks && BrkBase - pick < bks.Count;
            if (brk) id = _brkKinds![BrkBase - pick].Asset;
            string glyph = pick == -1 ? "☗" : pick == -2 ? "▦" : brk ? "⚱" : named ? "■" : "▧";
            if (pick == -1) text = "Spawn point";
            else if (pick == -2) text = "Terrain";
            var img = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(2) };
            var pic = new Border
            {
                Height = 58, CornerRadius = new CornerRadius(6), ClipToBounds = true, Background = Brush.Parse("#15120D"),
                Child = new Grid { Children = { new TextBlock { Text = glyph, FontSize = 20, Foreground = Brush.Parse("#6F6350"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, img } },
            };
            if (id is not null) _ = LoadThumb(id, img);
            var tile = new StackPanel
            {
                Width = 66,
                Children =
                {
                    pic,
                    new TextBlock { Text = text.Replace('_', ' '), FontSize = 10, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 3, 0, 0), Height = 30, LineHeight = 13 },
                },
            };
            ToolTip.SetTip(tile, rows[i].Trim());
            list.Add(tile);
        }
        return list;
    }

    async Task LoadThumb(string id, Image img)
    {
        if (!_thumbCache.TryGetValue(id, out var bmp))
        {
            bmp = await Task.Run(() =>
            {
                try
                {
                    if (_api.Thumb(id) is not { } path) return null;
                    using var fs = File.OpenRead(path);
                    return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(fs, 112, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
                }
                catch { return null; }
            });
            _thumbCache[id] = bmp;
        }
        if (bmp is not null) img.Source = bmp;
    }

    // ── the palette preview ─────────────────────────────────────────────────────────────────

    readonly SceneView _palPreview = new() { Height = 150 };
    readonly TextBlock _palPreviewLab = Hint("Pick a piece to see it here.");
    int _previewTicket;

    Control BuildPalettePreview()
    {
        var frame = new Border
        {
            CornerRadius = new CornerRadius(8), ClipToBounds = true, BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(1),
            Child = _palPreview, Margin = new Thickness(0, 4, 0, 0),
        };
        ToolTip.SetTip(frame, "drag to turn it · wheel to zoom");
        return new StackPanel { Margin = new Thickness(0, 10, 0, 0), Children = { Lab("Preview"), frame, WithTop(_palPreviewLab, 4) } };
    }

    /// <summary>The palette row as a model you can turn, before it is dropped in.</summary>
    async Task ShowPreview(string key, string label, Func<Task<SceneView.MeshInfo?>> load)
    {
        int t = ++_previewTicket;
        _palPreviewLab.Text = "loading " + label + "…";
        var info = await load();
        if (t != _previewTicket) return;
        if (info is null) { _palPreviewLab.Text = label + " — could not be read"; _palPreview.SetItems([], null); return; }
        var ab = key.StartsWith("entity:") ? EntityBasis(key["entity:".Length..]) : null;
        var it = new Placed { Key = key, AssetBasis = ab };
        _palPreview.SetItems([it], null);
        var (mn, mx) = it.WorldBox(info);
        _palPreview.FrameBounds(mn, mx);
        var s = mx - mn;
        _palPreviewLab.Text = $"{label} · {s.X / 100:0.0} × {s.Y / 100:0.0} × {s.Z / 100:0.0} m · {info.Tris:N0} tris";
    }

    // ── several selected ────────────────────────────────────────────────────────────────────

    /// <summary>Pieces picked with Shift besides <see cref="_sel"/>; Delete and drags take them all.</summary>
    readonly HashSet<LevelItem> _multi = [];

    IEnumerable<LevelItem> AllSelected() => _sel is null ? _multi : _multi.Append(_sel).Distinct();

    void ToggleMulti(LevelItem it)
    {
        if (_sel == it) { _sel = _multi.FirstOrDefault(); if (_sel is not null) _multi.Remove(_sel); }
        else if (!_multi.Remove(it)) { if (_sel is not null) _multi.Add(_sel); _sel = it; }
        _selWhole = null;
        RefreshTree(); ShowProps(); Redraw();
        Status(selected: AllSelected().Count() is var n && n > 1 ? $"{n} pieces" : _sel?.P.Label ?? "—");
    }

    /// <summary>Delete whatever is selected: the pieces, or the terrain / spawn picked in the tree.</summary>
    void DeleteSelection()
    {
        if (_selWhole == "terrain" && _terrain is not null && _sel is null) { Remember(); _terrain = null; _grid = null; _selWhole = null; RebuildTerrain(); if (_tool == "sculpt") SetTool("select"); Changed(null); Toast("Terrain deleted"); return; }
        if (_selWhole == "spawn" && _spawn is not null && _sel is null) { Remember(); _spawn = null; _selWhole = null; Changed(null); Toast("Spawn point deleted"); return; }
        var doomed = AllSelected().ToList();
        if (doomed.Count == 0) return;
        Remember();
        foreach (var it in doomed) _level.Remove(it);
        _multi.Clear();
        Changed(null);
        Toast(doomed.Count == 1 ? "Deleted" : $"Deleted {doomed.Count} objects");
    }

    void DeleteRow(string kind, LevelItem? it)
    {
        if (kind == "item" && it is not null)
        {
            Remember();
            _level.Remove(it); _multi.Remove(it);
            if (_sel == it) _sel = null;
            Changed(_sel);
            Toast("Deleted");
        }
        else { _sel = null; _multi.Clear(); _selWhole = kind; DeleteSelection(); }
    }
}
