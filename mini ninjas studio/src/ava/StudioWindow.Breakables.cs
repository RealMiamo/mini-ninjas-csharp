using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Breakables in the Level Editor -- barrels and vases you smash open, with the loot they drop
/// (the Python editor's Breakables palette and loot panel). The kinds and how many of each a level
/// can hold come from the template level the build starts from (<see cref="Breakables"/>).
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "props didnt work i put down a few barrels in the editor but didnt show up in
/// game i also dont have the settings too change whats innside the barrel like in the python
/// version".) A barrel picked from the PROPS list is the same mesh (its asset id is the breakable's
/// whole mesh), so it becomes a breakable too: in game it is the template's own barrel, loot and all.
/// </remarks>
public partial class StudioWindow
{
    List<Breakables.Kind>? _brkKinds;
    Task? _brkLoading;
    string _palCat = "props";
    const int BrkBase = -1000;

    string? TemplateZip()
    {
        var play = LevelBuild.PlayDir(Api.AppDir, _api.GamePath());
        return (play is null ? null : LevelBuild.FindBase(play)) ?? LevelBuild.FindBase(_api.GamePath());
    }

    /// <summary>The template's breakable kinds, read once in the background (a PRP walk, ~1 s).</summary>
    void EnsureBreakables()
    {
        if (_brkKinds is not null || _brkLoading is not null) return;
        var zip = TemplateZip();
        if (zip is null) { _brkKinds = []; return; }
        _brkLoading = Task.Run(() =>
        {
            try { return Breakables.Catalogue(zip); }
            catch (Exception e) { App.Log("breakables", e); return []; }
        }).ContinueWith(t => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _brkKinds = t.Result;
            _brkLoading = null;
            if (_levelView is not null && _palCat is "breakables" or "all") FilterPalette();
        }));
    }

    Breakables.Kind? KindOf(string key) => _brkKinds?.FirstOrDefault(k => k.Key == key);

    /// <summary>The breakable kind whose whole mesh IS this library entity, if any.</summary>
    Breakables.Kind? KindForEntity(string id) => _brkKinds?.FirstOrDefault(k => k.Asset == id);

    /// <summary>A breakable to place: the library entity of its mesh (textured), else its mesh straight from the template.</summary>
    async Task<LevelItem?> BreakableGhost(Breakables.Kind k)
    {
        var name = k.Label;
        if (k.Asset is { } aid && Directory.Exists(Path.Combine(Api.AppDir, "game assets", "entities", aid)))
        {
            var ei = await LoadParts(_lView, "entity:" + aid, () => _api.EntityParts(aid));
            if (ei is not null)
                return new LevelItem { Entity = aid, Breakable = k.Key, Loot = new(k.Loot), P = new Placed { Key = "entity:" + aid, Label = name, Ghost = true, AssetBasis = EntityBasis(aid) } };
        }
        var key = "brk:" + k.Key;
        if (!_lView.HasMesh(key) && TemplateZip() is { } zip)
        {
            var m = await Task.Run(() => Breakables.WholeMesh(zip, k.WholePrim));
            if (m is null) return null;
            _lView.AddMesh(key, m.Value.Pos, m.Value.Idx);
        }
        return new LevelItem { Breakable = k.Key, Loot = new(k.Loot), P = new Placed { Key = key, Label = name, Ghost = true } };
    }

    /// <summary>How many of a kind the level already has, against how many the level file can hold.</summary>
    bool BreakableRoom(string key, out string why)
    {
        why = "";
        var k = KindOf(key);
        if (k is null) return true;
        int have = _level.Count(x => x.Breakable == key);
        if (have < k.Count) return true;
        why = $"This level can hold {k.Count} of those — the template ships {k.Count} {k.Label.ToLowerInvariant()} groups to claim.";
        return false;
    }

    /// <summary>A breakable's mesh by kind, for drawing one that came without a library entity.</summary>
    async Task<SceneView.MeshInfo?> BreakableMesh(string kindKey)
    {
        var key = "brk:" + kindKey;
        if (_lView.HasMesh(key)) return _lView.Info(key);
        EnsureBreakables();
        for (int w = 0; w < 50 && _brkKinds is null; w++) await Task.Delay(100);
        if (KindOf(kindKey) is not { } k || TemplateZip() is not { } zip) return null;
        var m = await Task.Run(() => Breakables.WholeMesh(zip, k.WholePrim));
        return m is null ? null : _lView.AddMesh(key, m.Value.Pos, m.Value.Idx);
    }

    // ── the loot panel ──────────────────────────────────────────────────────────────────────

    /// <summary>What the selected breakable drops: a row per item (count, remove) and a picker to add one.</summary>
    void LootPanel(LevelItem it)
    {
        _props.Children.Add(Lab("Drops when broken", 14));
        if (it.Loot.Count == 0) _props.Children.Add(Hint("Nothing — it breaks empty."));
        foreach (var (key, count) in it.Loot.OrderBy(kv => Array.FindIndex(Breakables.Items, i => i.Key == kv.Key)).ToList())
        {
            var n = NumBox(1); n.Minimum = 1; n.Maximum = 99; n.Value = count; n.Width = 64; n.MinWidth = 0;
            string k = key;
            n.ValueChanged += (_, _) => { if (n.Value is { } v) { Remember(); it.Loot[k] = (int)v; _levelDirty = true; ShowLevelState(); } };
            var del = new Button { Content = "✕", Width = 26 }; del.Classes.Add("tool");
            ToolTip.SetTip(del, "Take it out");
            del.Click += (_, _) => { Remember(); it.Loot.Remove(k); _levelDirty = true; ShowProps(); ShowLevelState(); };
            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { n, del } };
            DockPanel.SetDock(right, Dock.Right);
            _props.Children.Add(new DockPanel { Margin = new Thickness(0, 0, 0, 4), Children = { right, new TextBlock { Text = Breakables.ItemLabel(key), VerticalAlignment = VerticalAlignment.Center } } });
        }
        var pick = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Add an item…" };
        pick.Classes.Add("inp");
        var free = Breakables.Items.Where(i => !it.Loot.ContainsKey(i.Key)).ToList();
        pick.ItemsSource = free.Select(i => $"{i.Label}   ·   {i.Group}").ToList();
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedIndex < 0 || pick.SelectedIndex >= free.Count) return;
            Remember();
            it.Loot[free[pick.SelectedIndex].Key] = free[pick.SelectedIndex].Key == "Coins" ? 5 : 1;
            _levelDirty = true; ShowProps(); ShowLevelState();
        };
        _props.Children.Add(WithTop(pick, 6));
        var reset = Sbtn("As the game has it");
        ToolTip.SetTip(reset, "The loot the level's own copies of this carry");
        reset.Click += (_, _) => { if (KindOf(it.Breakable) is { } k) { Remember(); it.Loot = new(k.Loot); _levelDirty = true; ShowProps(); ShowLevelState(); } };
        _props.Children.Add(WithTop(reset, 6));
        var kind = KindOf(it.Breakable);
        if (kind is not null) _props.Children.Add(WithTop(Hint($"{_level.Count(x => x.Breakable == it.Breakable)} of {kind.Count} used in this level."), 6));
    }

    // ── palette categories ──────────────────────────────────────────────────────────────────

    readonly Dictionary<string, Button> _palChips = [];

    Control PaletteChips()
    {
        var chips = new WrapPanel();
        foreach (var (key, name, live) in new[] { ("all", "All", true), ("props", "Props", true), ("enemies", "Enemies", false), ("breakables", "Breakables", true), ("pickups", "Pickups", false), ("emitters", "Emitters", false), ("effects", "Effects", false), ("lights", "Lights", false), ("sounds", "Sounds", false) })
        {
            var c = new Button { Content = name };
            c.Classes.Add("chip");
            if (key == _palCat) c.Classes.Add("on");
            if (!live) { c.Classes.Add("soon"); ToolTip.SetTip(c, "Not in the C# studio yet"); }
            else
            {
                string k = key;
                c.Click += (_, _) =>
                {
                    _palCat = k;
                    foreach (var (ck, cb) in _palChips) cb.Classes.Set("on", ck == k);
                    if (k is "breakables" or "all") EnsureBreakables();
                    FilterPalette();
                };
            }
            _palChips[key] = c;
            chips.Children.Add(c);
        }
        return chips;
    }

    /// <summary>The breakable rows for the palette (codes BrkBase - k), filtered by the search.</summary>
    void AddBreakableRows(List<string> rows, string q)
    {
        if (_palCat is not ("breakables" or "all")) return;
        if (_brkKinds is null) { EnsureBreakables(); return; }
        for (int k = 0; k < _brkKinds.Count; k++)
        {
            var kind = _brkKinds[k];
            if (q.Length > 0 && !kind.Label.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            _palShown.Add(BrkBase - k);
            rows.Add($"{kind.Label} ×{kind.Count}");
        }
    }

    /// <summary>A terrain-coloured 2×2 texture: the game's ground grass is a white texture times this tint.</summary>
    static readonly byte[] GrassRgba = [75, 93, 33, 255, 75, 93, 33, 255, 75, 93, 33, 255, 75, 93, 33, 255];
}
