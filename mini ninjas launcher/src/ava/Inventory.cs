using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MiniNinjas.Launcher.Skins;
using MiniNinjas.Mods;

namespace MiniNinjas.Ava;

/// <summary>
/// The Inventory: pick a ninja, pick the ninja or their weapon, pick a skin.
/// </summary>
/// <remarks>
/// As the author asked for it (2026-12-10): filtered "by first ninja then ninja weapon", pictures with the name
/// under, showing the skin that is selected; and the skins as H1Z1 has them, except that ONE click shows a
/// skin and a DOUBLE click keeps it.
/// <para>
/// ⚠ NOTHING IS REBUILT BY A CLICK ON A SKIN: the second click of a double click has to land on the same
/// tile as the first. Clicks recolour what is there.
/// </para>
/// </remarks>
internal sealed class Inventory
{
    static string _ninja = "hiro", _part = "hiro.body";
    const string Aim = "crosshair";       // the crosshair is picked like one of their things (CrosshairPage)
    static bool _aiming;
    static readonly Dictionary<string, Bitmap> _pics = [];       // by what is in the picture, so a return visit is instant
    static bool _loading, _failed;
    static string _why = "";

    readonly MainWindow _w;
    readonly SkinInventory _inv;
    SkinRow _shown;                     // the skin in the big picture
    TileBox? _clicked;                  // the tile the last click was on
    Scene? _scene;
    float _turn;
    bool _drawing, _again, _dragging;
    Point _from;

    readonly StackPanel _ninjas = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    readonly StackPanel _things = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    readonly WrapPanel _tiles = new();
    readonly TextBlock _tilesTitle = new(), _tilesCount = new();
    readonly Image _big = new() { Stretch = Stretch.Uniform };
    readonly Border _stage = new();
    readonly CrosshairPage _aimPage;
    Control? _skinsView;
    readonly TextBlock _name = new(), _by = new(), _state = new();
    sealed class TileBox { public required Border Box, Tick; public required SkinRow Skin; public required Image Pic; public required TextBlock Label; public Border? Fresh; }
    readonly List<TileBox> _tileList = [];
    int _job;

    // ── another player's (the author 2026-12-14: "i want too be able too browse others inventory") ──
    static string? _viewing;
    readonly string? _them;                             // whose inventory this is, when it isn't yours
    readonly string _theirName = "";
    Dictionary<string, string> _theirs = [];            // what they wear in multiplayer
    readonly Button _give = Green("Give"), _take = LinkButton("Take it away");
    HashSet<string> _unseen = [];                       // items given to you that you haven't looked at (NEW)

    // the search over the tiles (the author 2026-12-21: "i also want too be able too search frouh the skins"): by name, maker or
    // file; kept while moving between ninjas and things, and the other things with skins by that name are links under it
    static string _find = "";
    readonly TextBox _search = Panels.SearchBox(_find, "Search skins", 170, 15);
    readonly WrapPanel _elsewhere = new() { Margin = new Thickness(16, 0, 16, 6), IsVisible = false };
    readonly DispatcherTimer _findLater = new() { Interval = TimeSpan.FromMilliseconds(180) };

    // presets (their suits and more in any colour)
    readonly Button _add = Green("Add preset");
    readonly Border _editor = new() { BorderBrush = Brush.Parse("#12FFFFFF"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 10, 16, 11), IsVisible = false };
    readonly ColourPicker _picker = new() { Width = 220, Height = 116 };
    readonly TextBox _called = Field(190, 24), _code = Field(96, 7);
    readonly TextBlock _colourOf = new() { Foreground = Text, FontSize = 12.5, FontWeight = FontWeight.SemiBold };
    readonly StackPanel _colours = new() { Orientation = Orientation.Horizontal, Spacing = 6 };     // which one is being changed, for what has several
    readonly CheckBox _hides = new() { Foreground = Text, FontSize = 12, MinHeight = 0, Margin = new Thickness(8, 0, 0, 0) };
    readonly Button _own = LinkButton("Game's own");
    int _which;
    readonly Button _delete = LinkButton("");
    readonly Button _keepIt = Green("Save preset");
    readonly DispatcherTimer _saveName = new() { Interval = TimeSpan.FromMilliseconds(500) }, _unsure = new() { Interval = TimeSpan.FromSeconds(3) };
    bool _typed;                        // the name in the box is not saved yet
    bool _making, _makeAgain;

    const int PickW = 62, PickH = 70;       // (Hiro's five things and the six ninjas side by side)

    static readonly IBrush Plain = Brush.Parse("#12FFFFFF"), Lit = Brush.Parse("#B3FFFFFF"), Worn = Brush.Parse("#62B83C"),
        Back = Brush.Parse("#33000000"), BackLit = Brush.Parse("#24FFFFFF"), Dim = Brush.Parse("#73FFFFFF"), Text = Brush.Parse("#E0FFFFFF");

    Inventory(MainWindow w)
    {
        _w = w; _inv = w.Api.Wardrobe;
        var acc = w.Api.Accounts;
        // ⚠ a player who blocked you can't be looked at (like their profile)
        if (_viewing is { } key && acc.Me is { } me && key != me.Key && acc.AccountOf(key) is { } them && !acc.HasBlocked(key, me.Key))
        {
            _them = key; _theirName = acc.ProfileOf(key)?.Display ?? them.Name; _theirs = acc.LoadoutOf(key);
            _aiming = false;
        }
        else _viewing = null;
        _shown = WornOf(_part);
        _aimPage = new CrosshairPage(w, _inv.Crosshairs, Filters);
    }

    public static Control Build(MainWindow w)
    {
        SkinInventory inv;
        try { inv = w.Api.Wardrobe; }
        catch (Exception e) { return Panels.Card("INVENTORY", Panels.Empty("The skins could not be opened: " + e.Message)); }

        if (inv.Models is null)
        {
            if (w.GamePath.Length == 0 || !Directory.Exists(Path.Combine(w.GamePath, "Scenes")))
                return Panels.Card("INVENTORY", Panels.Empty("Set your game folder first (Settings). The ninjas in here come out of your game."));
            if (_failed) return Panels.Card("INVENTORY", Panels.Empty("The ninjas could not be read from your game: " + _why));
            if (!_loading)
            {
                _loading = true;
                var game = w.GamePath;
                _ = Task.Run(() =>
                {
                    try { inv.LoadModels(game); }
                    catch (Exception e) { _failed = true; _why = e.Message; }
                    Dispatcher.UIThread.Post(() => { _loading = false; w.SyncEnabledMods(); w.RefreshIf("INVENTORY"); });
                });
            }
            return Panels.Card("INVENTORY", Panels.Empty("Reading the ninjas from your game…\nThis takes a few seconds the first time."));
        }

        // multiplayer: what the account logged in now wears there (another may have logged in, an item been taken away)
        try { inv.Refit(); } catch { }
        var me = new Inventory(w);
        var card = Panels.Card(me._them is null ? "INVENTORY" : $"{me._theirName.ToUpperInvariant()}'S INVENTORY", me.Layout(), Panels.Link("Open mods/", () => w.Api.open_mods_folder()));
        // the mods folder may have changed since: look, and draw again only if it did
        var before = Sig(inv);
        _ = Task.Run(() =>
        {
            try { inv.Scan(); } catch { return; }
            if (Sig(inv) != before) Dispatcher.UIThread.Post(() => w.RefreshIf("INVENTORY"));
        });
        return card;
    }

    /// <summary>Open another player's inventory: what they own and wear in multiplayer (your own, when it is you).</summary>
    internal static void ShowOf(MainWindow w, string key)
    {
        _viewing = w.Api.Accounts.Me?.Key == key ? null : key;
        w.ShowTab(Array.IndexOf(MainWindow.TabNames, "INVENTORY"));
    }

    /// <summary>The tab shows your own inventory again (it was clicked, or another tab was).</summary>
    internal static void Mine() => _viewing = null;

    /// <summary>Whose inventory is showing, when it isn't your own (for tests).</summary>
    internal static string? Viewing => _viewing;

    /// <summary>What one thing wears here: yours, or theirs in multiplayer.</summary>
    SkinRow WornOf(string part) => _them is null ? _inv.Worn(part) : _inv.WornIn(_theirs, part);

    Func<string, SkinRow>? WornBy => _them is null ? null : WornOf;

    /// <summary>The multiplayer items with their locks: someone else's, or yours while multiplayer is on.</summary>
    bool ItemsView => _them is not null || _inv.Multiplayer;

    /// <summary>Whose items they are (null: logged out).</summary>
    string? Owner => _them ?? _w.Api.Accounts.Me?.Key;

    bool Locked(SkinRow s) =>
        s.How != "game" && (_them is null ? _inv.Locked(s) : !_w.Api.Accounts.Owns(_them, SkinInventory.ItemOf(s)));

    List<SkinRow> SkinsFor(string part)
    {
        if (_them is null) return _inv.For(part);
        var worn = WornOf(part);
        var items = _inv.Items(part);
        int custom = items.TakeWhile(s => s.Custom).Count();       // (the custom color right after Default, as in For)
        return [_inv.Get("default|" + part)!, .. items.Take(custom), .. worn.Preset ? [worn] : Array.Empty<SkinRow>(), .. items.Skip(custom)];
    }

    static string ItemName(SkinRow s) =>
        (s.Preset ? Presets.Of(s.Part)?.Custom ?? "Custom color" : s.Name) + $" ({NinjaParts.NinjaOf(s.Part).Name})";

    static string Sig(SkinInventory inv) => string.Join("\n", NinjaParts.Parts.SelectMany(p => inv.For(p.Key).Select(s => s.Id + s.Name + s.Print).Append(inv.Worn(p.Key).Id)));

    // ── the page ────────────────────────────────────────────────────────────────────────────
    Control Layout()
    {
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        filters.Children.Add(_ninjas);
        filters.Children.Add(new Border { Width = 1, Background = Plain, Margin = new Thickness(0, 6) });
        filters.Children.Add(_things);
        var strip = new Border
        {
            BorderBrush = Plain, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 10),
            Child = new ScrollViewer { Content = filters, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
        };

        _tilesTitle.Foreground = Text; _tilesTitle.FontSize = 14; _tilesTitle.FontWeight = FontWeight.SemiBold;
        _tilesCount.Foreground = Dim; _tilesCount.FontSize = 11.5; _tilesCount.Margin = new Thickness(8, 2, 0, 0);
        _add.Click += (_, _) => Add();
        ToolTip.SetTip(_add, "Make a new one in your own color");
        _search.Margin = new Thickness(8, 0, 8, 0);
        ToolTip.SetTip(_search, "Find a skin by its name, who made it or its file. Esc clears it.");
        ToolTip.SetShowDelay(_search, 900);
        _search.TextChanged += (_, _) => { _findLater.Stop(); _findLater.Start(); };
        _search.KeyUp += (_, e) => { if (e.Key == Key.Escape && (_search.Text ?? "").Length > 0) _search.Text = ""; };
        _findLater.Tick += (_, _) =>
        {
            _findLater.Stop();
            var find = (_search.Text ?? "").Trim();
            if (find == _find) return;
            _find = find;
            Tiles();
        };
        // (as tall with the button as without it)
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), MinHeight = 28, Margin = new Thickness(16, 9, 16, 5), Children = { _tilesTitle, _tilesCount, _search, _add } };
        _tilesTitle.VerticalAlignment = VerticalAlignment.Center; _tilesCount.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_tilesCount, 1); Grid.SetColumn(_search, 2); Grid.SetColumn(_add, 3);
        _tiles.Margin = new Thickness(12, 0, 4, 12);
        var left = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        left.Children.Add(head);
        DockPanel.SetDock(_elsewhere, Dock.Top);
        left.Children.Add(_elsewhere);
        _editor.Child = Editor();
        DockPanel.SetDock(_editor, Dock.Bottom);
        left.Children.Add(_editor);
        left.Children.Add(Panels.Scroll(_tiles));
        // ⚠ two clicks keep the skin the FIRST one was on: that one can move the list under the pointer (a preset's editor
        // comes or goes), and the second then lands on another skin, or on a button of the editor
        left.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.ClickCount >= 2 && _clicked is { } tile && e.GetCurrentPoint(left).Properties.IsLeftButtonPressed) { e.Handled = true; Keep(tile.Skin); }
            else _clicked = null;
        }, RoutingStrategies.Tunnel);

        // the skin being looked at, big
        _name.Foreground = Brushes.White; _name.FontSize = 16; _name.FontWeight = FontWeight.Bold; _name.TextTrimming = TextTrimming.CharacterEllipsis; _name.TextAlignment = TextAlignment.Center;
        _by.Foreground = Dim; _by.FontSize = 11.5; _by.TextAlignment = TextAlignment.Center; _by.TextTrimming = TextTrimming.CharacterEllipsis;
        _state.FontSize = 12; _state.TextAlignment = TextAlignment.Center; _state.Margin = new Thickness(0, 5, 0, 0); _state.TextWrapping = TextWrapping.Wrap;
        _give.Click += (_, _) => Give();
        _take.Click += (_, _) => Take();
        var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), Children = { _give, _take } };
        var words = new StackPanel { Margin = new Thickness(12, 8, 12, 12), Children = { _name, _by, _state, acts } };
        _stage.Background = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.45, RelativeUnit.Relative), GradientOrigin = new RelativePoint(0.5, 0.45, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.75, RelativeUnit.Relative), RadiusY = new RelativeScalar(0.62, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse("#40FFFFFF"), 0), new GradientStop(Color.Parse("#12FFFFFF"), 0.55), new GradientStop(Color.Parse("#00FFFFFF"), 1) },
        };
        _stage.Child = _big;
        _stage.ClipToBounds = true;
        _stage.Cursor = new Cursor(StandardCursorType.SizeWestEast);
        ToolTip.SetTip(_stage, "Drag to turn it around");
        ToolTip.SetShowDelay(_stage, 900);
        Turning();
        var right = new DockPanel();
        var sides = Sides();
        DockPanel.SetDock(sides, Dock.Top);
        right.Children.Add(sides);
        DockPanel.SetDock(words, Dock.Bottom);
        right.Children.Add(words);
        right.Children.Add(_stage);

        var main = new Grid { ColumnDefinitions = new ColumnDefinitions("*,290") };
        main.Children.Add(left);
        var rightBox = new Border { BorderBrush = Plain, BorderThickness = new Thickness(1, 0, 0, 0), Background = Brush.Parse("#1F000000"), Child = right };
        Grid.SetColumn(rightBox, 1);
        main.Children.Add(rightBox);

        var body = new DockPanel();
        if (_them is not null)
        {
            var bar = TheirBar();
            DockPanel.SetDock(bar, Dock.Top);
            body.Children.Add(bar);
        }
        DockPanel.SetDock(strip, Dock.Top);
        body.Children.Add(strip);
        _skinsView = main;
        body.Children.Add(new Panel { Children = { main, _aimPage.View } });

        Filters();
        if (_aiming) _aimPage.Show(_ninja); else Tiles();
        main.IsVisible = !_aiming; _aimPage.View.IsVisible = _aiming;
        return body;
    }

    /// <summary>
    /// Singleplayer | Multiplayer: two sets of skins to change between. The one that is on is the one shown here
    /// and the one the game starts in.
    /// </summary>
    Control Sides()
    {
        if (_them is not null)
            return new Border
            {
                Background = Back, BorderBrush = Plain, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(0, 8), Margin = new Thickness(12, 10, 12, 4),
                Child = new TextBlock { Text = "Multiplayer", Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center },
            };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        foreach (bool multi in new[] { false, true })
        {
            bool on = _inv.Multiplayer == multi;
            var half = new Border
            {
                Background = on ? BackLit : Brushes.Transparent, BorderBrush = on ? Lit : Brushes.Transparent, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(0, 6), Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock { Text = multi ? "Multiplayer" : "Singleplayer", Foreground = on ? Brushes.White : Dim, FontSize = 12, FontWeight = on ? FontWeight.Bold : FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
            };
            half.PointerEntered += (_, _) => { if (!on) half.Background = Plain; };
            half.PointerExited += (_, _) => { if (!on) half.Background = Brushes.Transparent; };
            half.PointerPressed += (_, e) => { if (!on && e.GetCurrentPoint(half).Properties.IsLeftButtonPressed) ChangeTo(multi); };
            ToolTip.SetTip(half, $"The skins you wear in {(multi ? "multiplayer" : "singleplayer")}");
            ToolTip.SetShowDelay(half, 900);
            Grid.SetColumn(half, multi ? 1 : 0);
            row.Children.Add(half);
        }
        return new Border { Background = Back, BorderBrush = Plain, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Margin = new Thickness(12, 10, 12, 4), Child = row };
    }

    void ChangeTo(bool multiplayer)
    {
        try { _inv.Use(multiplayer); }
        catch (Exception e) { _w.SetStatus("The skins could not be changed over: " + e.Message); return; }
        _w.SyncEnabledMods();
        var side = !multiplayer ? "Your singleplayer skins are on." : _w.Api.Accounts.Me is null ? "Multiplayer is on. Log in to wear your items." : "Your multiplayer items are on.";
        _w.SetStatus(side + (_w.LiveUpdate() ? " Changing it in the game…" : " Launch starts the game in them."));
        _w.RefreshIf("INVENTORY");
    }

    /// <summary>A picture with a name under it, to pick from.</summary>
    static Border Pick(string name, Image pic, bool on, double w, double h, Action click)
    {
        pic.Width = w; pic.Height = h; pic.Stretch = Stretch.Uniform;
        var b = new Border
        {
            Background = on ? BackLit : Back, BorderBrush = on ? Lit : Plain, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
            Padding = new Thickness(4, 4, 4, 5), Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel { Children = { pic, new TextBlock { Text = name, Foreground = on ? Brushes.White : Text, FontSize = 11.5, FontWeight = on ? FontWeight.Bold : FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center } } },
        };
        b.PointerEntered += (_, _) => { if (!on) b.Background = Brush.Parse("#1AFFFFFF"); };
        b.PointerExited += (_, _) => { if (!on) b.Background = Back; };
        b.PointerPressed += (_, e) => { if (e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) click(); };
        return b;
    }

    /// <summary>The two filters: the ninjas, then what the picked one has. Every picture is in the skin that is selected.</summary>
    void Filters()
    {
        _ninjas.Children.Clear(); _things.Children.Clear();
        foreach (var n in NinjaParts.All)
        {
            var pic = new Image();
            var body = n.Parts[0];
            _ = Fill(pic, body.Key, WornOf(body.Key), PickW, PickH);
            // (from the crosshair, to the next one's crosshair)
            _ninjas.Children.Add(Pick(n.Name, pic, n.Key == _ninja, PickW, PickH, () => Go(n.Key, _aiming ? Aim : n.Parts[0].Key)));
        }
        var mine = NinjaParts.Ninja(_ninja)!;
        // the weapon first, then the outfit and whatever else they carry
        foreach (var p in mine.Parts.OrderBy(p => p.Kind switch { "weapon" => 0, "ninja" => 1, _ => 2 }))
        {
            var pic = new Image();
            _ = Fill(pic, p.Key, WornOf(p.Key), PickW, PickH);
            _things.Children.Add(Pick(p.Kind == "ninja" ? "Outfit" : p.Label, pic, p.Key == _part && !_aiming, PickW, PickH, () => Go(_ninja, p.Key)));
        }
        // and the crosshair they aim with (yours only: it isn't an item)
        if (_them is not null) return;
        var aim = new Image();
        _things.Children.Add(Pick("Crosshair", aim, _aiming, PickW, PickH, () => Go(_ninja, Aim)));
        CrosshairPage.Picture(aim, _inv.Crosshairs.Used(_ninja), PickW);
        ToolTip.SetTip(_things.Children[^1], _inv.Crosshairs.Own(_ninja) ? "Their own crosshair" : "The global crosshair");
        ToolTip.SetShowDelay(_things.Children[^1], 900);
    }

    void Go(string ninja, string part)
    {
        bool aim = part == Aim;
        if (aim ? _aiming && ninja == _ninja : !_aiming && part == _part) return;
        SaveName();
        _ninja = ninja; _turn = 0;
        _aiming = aim;
        if (!aim)
        {
            _part = part;
            _shown = WornOf(part);
            _editor.IsVisible = false;          // (so that Show fills it in)
        }
        Filters();
        if (aim) _aimPage.Show(ninja); else Tiles();
        if (_skinsView is not null) _skinsView.IsVisible = !aim;
        _aimPage.View.IsVisible = aim;
    }

    // ── the skins ───────────────────────────────────────────────────────────────────────────

    /// <summary>Is it one the search box asks for: by its name, who made it, its file (or, for a color, what it is)?</summary>
    bool Found(SkinRow s) =>
        s.Name.Contains(_find, StringComparison.OrdinalIgnoreCase) || s.Author.Contains(_find, StringComparison.OrdinalIgnoreCase) ||
        s.File.Contains(_find, StringComparison.OrdinalIgnoreCase) ||
        (s.Preset && (Presets.Of(s.Part)?.Custom ?? "").Contains(_find, StringComparison.OrdinalIgnoreCase));

    /// <summary>While searching: the other things that have skins by that name, to go to with a click.</summary>
    void Elsewhere()
    {
        _elsewhere.Children.Clear();
        if (_find.Length > 0)
            foreach (var n in NinjaParts.All)
                foreach (var p in n.Parts)
                {
                    if (p.Key == _part) continue;
                    int found;
                    try { found = SkinsFor(p.Key).Count(Found); } catch { continue; }
                    if (found == 0) continue;
                    var go = LinkButton($"{(p.Kind == "ninja" ? n.Name : $"{n.Name}'s {p.Label.ToLowerInvariant()}")} ({found})");
                    go.Margin = new Thickness(0, 0, 14, 0);
                    go.Foreground = Text;
                    var (ninja, part) = (n.Key, p.Key);
                    go.Click += (_, _) => Go(ninja, part);
                    _elsewhere.Children.Add(go);
                }
        if (_elsewhere.Children.Count > 0)
            _elsewhere.Children.Insert(0, new TextBlock { Text = "Also found for:", Foreground = Dim, FontSize = 12, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
        _elsewhere.IsVisible = _elsewhere.Children.Count > 0;
    }
    void Tiles()
    {
        var part = NinjaParts.Part(_part)!;
        var ninja = NinjaParts.NinjaOf(_part);
        var skins = SkinsFor(_part);
        List<SkinRow> shown = _find.Length == 0 ? skins : [.. skins.Where(Found)];
        int job = ++_job;
        var acc = _w.Api.Accounts;
        _unseen = _them is null && _inv.Multiplayer && acc.Me is { } me ? [.. acc.ItemsOf(me.Key).Where(o => !o.Seen).Select(o => o.Item)] : [];
        _tilesTitle.Text = part.Kind == "ninja" ? ninja.Name : $"{ninja.Name}'s {part.Label.ToLowerInvariant()}";
        // Tora's claws: nothing to paint (they are his body's), but a weapon can go in his hands instead
        bool claws = part.Slots.Length == 0;
        _tilesCount.Text = claws && skins.Count == 1 ? "" : skins.Count == 1 ? (ItemsView ? "" : "no skins yet") : $"{skins.Count - 1} {(claws ? "weapon" : "skin")}{(skins.Count == 2 ? "" : "s")}";
        if (ItemsView && _inv.Items(_part) is { Count: > 0 } items)
            _tilesCount.Text = _them is null && acc.Me is null ? "Log in to use your multiplayer items" : $"{items.Count(s => !Locked(s))} of {items.Count} unlocked";
        if (_find.Length > 0) _tilesCount.Text = shown.Count == 0 ? $"nothing called \"{_find}\" here" : $"{shown.Count} found";
        // presets are made from the custom color: not of someone else's, not while it is locked
        _add.IsVisible = Presets.Can(_part) && _them is null && !(ItemsView && skins.FirstOrDefault(x => x.Custom) is { } custom && Locked(custom));
        _tiles.Children.Clear(); _tileList.Clear();

        if (claws && skins.Count == 1)
            _tiles.Children.Add(new TextBlock { Text = "Tora's claws are part of the outfit, so they change with it.", Foreground = Dim, FontSize = 12.5, Margin = new Thickness(6, 4), TextWrapping = TextWrapping.Wrap });
        else
        {
            foreach (var s in shown) _tiles.Children.Add(Tile(s));
            if (_find.Length > 0) { }                  // (searching: the count says what was found)
            else if (skins.Count == 1 && ItemsView)
                _tiles.Children.Add(new TextBlock { Text = "Nothing to unlock for this yet.", Foreground = Dim, FontSize = 12, Margin = new Thickness(14, 60, 0, 0), MaxWidth = 220, TextWrapping = TextWrapping.Wrap });
            else if (skins.Count == 1)
                _tiles.Children.Add(new TextBlock { Text = $"Add a mod with a skin for {(part.Kind == "ninja" ? ninja.Name : "this")} and it shows up here.", Foreground = Dim, FontSize = 12, Margin = new Thickness(14, 60, 0, 0), MaxWidth = 220, TextWrapping = TextWrapping.Wrap });
        }
        Mark();
        Show(skins.FirstOrDefault(x => x.Id == _shown.Id) ?? WornOf(_part));
        Elsewhere();

        // one after another, so the first ones are there quickly
        var todo = _tileList.ToList();
        _ = Task.Run(async () =>
        {
            foreach (var t in todo)
            {
                if (job != _job) return;
                await Dispatcher.UIThread.InvokeAsync(() => Fill(t.Pic, t.Skin.Part, t.Skin, 112, 104));
            }
        });
    }

    Border Tile(SkinRow s)
    {
        var pic = new Image { Width = 112, Height = 104, Stretch = Stretch.Uniform };
        var tick = new Border
        {
            Background = Worn, CornerRadius = new CornerRadius(9), Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = "✓", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var label = new TextBlock { Text = s.Name, Foreground = Text, FontSize = 12, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 2, 2, 1) };
        // multiplayer: locked until the account owns it; NEW when it was given and not looked at yet
        bool locked = ItemsView && Locked(s);
        var padlock = new Border
        {
            Background = Brush.Parse("#D9101317"), CornerRadius = new CornerRadius(9), Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = "🔒", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            IsVisible = locked,
        };
        var fresh = new Border
        {
            Background = Brush.Parse("#4FA82A"), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = "NEW", Foreground = Brushes.White, FontSize = 9.5, FontWeight = FontWeight.Bold },
            IsVisible = !locked && _unseen.Contains(SkinInventory.ItemOf(s)),
        };
        if (locked) { pic.Opacity = 0.35; label.Foreground = Dim; }
        var box = new Border
        {
            Width = 124, Margin = new Thickness(0, 0, 8, 8), CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(2), Background = Back, BorderBrush = Plain,
            Padding = new Thickness(4), Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel { Children =
            {
                new Panel { Children = { pic, tick, padlock, fresh } },
                label,
            } },
        };
        ToolTip.SetTip(box, locked ? (_them is not null ? $"{_theirName} doesn't have it" : _w.Api.Accounts.Me is null ? "Log in to use your multiplayer items" : "Locked in multiplayer. An admin can give it to you.") :
            s.How == "game" ? "The game's own look" : s.Custom ? $"Pick your own color for {Presets.Of(s.Part)?.What}" : s.Preset ? "Your preset. Right-click it to delete it." : s.Mobile ? $"{s.Name}, from Mini Ninjas Mobile" : s.Borrowed ? $"{s.Name}, from the game" : $"{s.Name}{(s.Author.Length > 0 ? " by " + s.Author : "")}\n{s.File}");
        ToolTip.SetShowDelay(box, 900);
        // ⚠ the tile says which skin: a preset's name and colour change while it is here
        var tile = new TileBox { Box = box, Tick = tick, Skin = s, Pic = pic, Label = label, Fresh = fresh };
        if (s.Preset && !s.Custom && _them is null)
        {
            var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
            menu.Items.Add(Panels.Item("Delete", () => Delete(tile.Skin)));
            box.ContextFlyout = menu;
        }
        box.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) return;
            // one click shows it, two keep it
            _clicked = tile;
            Show(tile.Skin);
        };
        _tileList.Add(tile);
        return box;
    }

    /// <summary>Colour the tiles: green with a tick is the one that is kept, white is the one being looked at.</summary>
    void Mark()
    {
        var worn = WornOf(_part).Id;
        foreach (var t in _tileList)
        {
            t.Tick.IsVisible = t.Skin.Id == worn;
            t.Box.BorderBrush = t.Skin.Id == _shown.Id && t.Skin.Id != worn ? Lit : t.Skin.Id == worn ? Worn : Plain;
            t.Box.Background = t.Skin.Id == _shown.Id ? BackLit : Back;
        }
        bool on = _shown.Id == worn;
        var part = NinjaParts.Part(_part)!;
        _name.Text = part.Slots.Length == 0 && _shown.How == "game" ? part.Label : _shown.Name;
        _by.Text = _shown.Author.Length > 0 ? "by " + _shown.Author : _shown.How == "game" ? "the game's own" : _shown.Custom ? "your own color" : _shown.Preset ? "your preset" : _shown.Mobile ? "from Mini Ninjas Mobile" : _shown.Borrowed ? "from the game" : "";
        _state.Text = on ? "✓ Selected" : "Double-click it to select it";
        _state.Foreground = on ? Brush.Parse("#8BD968") : Brush.Parse("#A6FFFFFF");
        bool locked = ItemsView && Locked(_shown);
        if (_them is not null) _state.Text = on ? "✓ Wearing it" : locked ? "🔒 Doesn't have it" : "Has it";
        else if (locked) _state.Text = _w.Api.Accounts.Me is null ? "🔒 Log in to use your multiplayer items" : "🔒 Locked in multiplayer. An admin can give it to you.";
        if (locked) _state.Foreground = Brush.Parse("#E8A0A0");

        // an admin gives it, or takes it away (yours too)
        bool admin = ItemsView && _shown.How != "game" && Owner is not null && _w.Api.Accounts.AmAdmin;
        _give.IsVisible = admin && locked;
        _take.IsVisible = admin && !locked;
        _give.Content = _them is null ? "Unlock it (admin)" : $"Give it to {_theirName}";
        ToolTip.SetTip(_take, _them is null ? "Take it out of your own multiplayer inventory" : $"Take it out of {_theirName}'s inventory");
    }

    void Show(SkinRow s)
    {
        SaveName();
        bool same = _editor.IsVisible && _shown.Id == s.Id;
        _shown = s;
        Mark();
        bool edit = s.Preset && _them is null && !(ItemsView && Locked(s));
        if (edit && !same) Edit(s);
        _editor.IsVisible = edit;
        if (_unseen.Remove(SkinInventory.ItemOf(s)))
        {
            try { _w.Api.Accounts.SeeItem(SkinInventory.ItemOf(s)); } catch { }
            foreach (var t in _tileList.Where(t => SkinInventory.ItemOf(t.Skin) == SkinInventory.ItemOf(s))) if (t.Fresh is { } f) f.IsVisible = false;
        }
        Redraw();
    }

    /// <summary>Make the big picture of the skin that is shown, off the window's thread; if that changes meanwhile, again.</summary>
    void Redraw()
    {
        if (_making) { _makeAgain = true; return; }
        _making = true;
        var (part, s) = (_part, _shown);
        _ = Task.Run(() =>
        {
            Scene? scene = null;
            try { scene = _inv.Show(part, s, WornBy); } catch { }
            Dispatcher.UIThread.Post(() =>
            {
                _making = false;
                if (_shown.Id == s.Id && _part == part) { _scene = scene; Draw(); }
                if (_makeAgain) { _makeAgain = false; Redraw(); }
            });
        });
    }

    void Keep(SkinRow s)
    {
        SaveName();
        if (_them is not null) { _w.SetStatus($"This is {_theirName}'s inventory: they pick what they wear."); return; }
        if (ItemsView && Locked(s))
        {
            _w.SetStatus(_w.Api.Accounts.Me is null ? "Log in to wear your multiplayer items." : $"{s.Name} is locked in multiplayer. An admin can give it to you.");
            return;
        }
        s = _inv.Get(s.Id) ?? s;
        // ⚠ WEARING A SKIN SWITCHES ITS MOD ON, so a mod with code of its own gets the same warning here
        // as a tick in the Mods tab (the author 2026-12-13: it used to go on without one, and its code was then
        // just skipped at Launch)
        if (s.File.Length > 0 && !_w.EnabledMods().Contains(s.File)
            && _w.Mods.OfType<JsonObject>().FirstOrDefault(m => string.Equals(m["filename"]?.ToString(), s.File, StringComparison.OrdinalIgnoreCase)) is { } mod
            && mod["has_code"] is JsonValue hc && hc.TryGetValue<bool>(out var has) && has
            && !MiniNinjas.Launcher.CodeMods.Allowed(MiniNinjas.Launcher.Api.AppDir).Contains(s.File))
        {
            Panels.ConfirmCode(_w, mod, s.File, () => Keep(s));
            return;
        }
        try { _inv.Wear(s.Id); }
        catch (Exception e) { _w.SetStatus("That skin could not be selected: " + e.Message); return; }
        _w.SyncEnabledMods();
        _shown = s;
        Mark();
        Filters();               // the pictures up there wear it now
        var part = NinjaParts.Part(_part)!;
        var what = part.Kind == "ninja" ? NinjaParts.NinjaOf(_part).Name : $"{NinjaParts.NinjaOf(_part).Name}'s {part.Label.ToLowerInvariant()}";
        // ⚠ THE GAME IS RUNNING: it changes there too (the level reloads where you are), no relaunch
        bool live = _w.LiveUpdate();
        _w.SetStatus(s.How == "game" ? $"{what}: back to the game's own look." + (live ? " Changing it in the game…" : "")
                                     : $"{what}: {s.Name}." + (live ? " Changing it in the game…" : " Press Launch to see it in the game."));
    }

    // ── an admin's (the author 2026-12-14: "i want an admin account that can give other users inventory items / skins") ──

    void Give()
    {
        if (Owner is not { } to) return;
        var s = _shown;
        string? bad;
        try { bad = _w.Api.Accounts.Give(to, SkinInventory.ItemOf(s)); } catch (Exception e) { bad = "It could not be given: " + e.Message; }
        if (bad is not null) { _w.SetStatus(bad); return; }
        _w.SetStatus(_them is null ? $"{ItemName(s)} is unlocked. Double-click it to wear it." : $"Gave {_theirName} {ItemName(s)}.");
        Tiles();
    }

    void Take()
    {
        if (Owner is not { } from) return;
        var s = _shown;
        string? bad;
        try { bad = _w.Api.Accounts.Take(from, SkinInventory.ItemOf(s)); } catch (Exception e) { bad = "It could not be taken away: " + e.Message; }
        if (bad is not null) { _w.SetStatus(bad); return; }
        Changed();
        _w.SetStatus(_them is null ? $"{ItemName(s)} is locked again." : $"Took {ItemName(s)} away from {_theirName}.");
    }

    /// <summary>Their items changed: what they wear may have too.</summary>
    void Changed()
    {
        if (_them is not null) _theirs = _w.Api.Accounts.LoadoutOf(_them);
        else if (_inv.Refit()) _w.LiveUpdate();         // (taken off in the game too, if it is running)
        if (_inv.Get(_shown.Id) is null) _shown = WornOf(_part);
        Filters();
        Tiles();
    }

    void Everything(bool give)
    {
        if (Owner is not { } who) return;
        var acc = _w.Api.Accounts;
        int n = 0;
        foreach (var s in _inv.Items())
        {
            var item = SkinInventory.ItemOf(s);
            if (acc.Owns(who, item) == give) continue;
            if ((give ? acc.Give(who, item) : acc.Take(who, item)) is { } bad) { _w.SetStatus(bad); return; }
            n++;
        }
        Changed();
        var whose = _them is null ? "your" : _theirName + "'s";
        _w.SetStatus(n == 0 ? (give ? "They already have everything." : "There was nothing to take away.")
                            : give ? $"Gave {n} item{(n == 1 ? "" : "s")}: {whose} inventory has everything now." : $"Took {n} item{(n == 1 ? "" : "s")} away: {whose} inventory is empty now.");
    }

    /// <summary>Above someone else's inventory: back to their profile, and what an admin can do.</summary>
    Control TheirBar()
    {
        var back = new Button
        {
            Content = $"←  Back to {_theirName.Replace("_", "__")}'s profile", FontSize = 12.5,     // "_" = shortcut mark in a button
            Foreground = Brush.Parse("#E6FFFFFF"), Background = Brush.Parse("#B3101317"),
            BorderBrush = Brush.Parse("#26FFFFFF"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 4),
            VerticalAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand),
        };
        var key = _them!;
        back.Click += (_, _) => { Mine(); ProfilePage.Show(_w, key); };
        var words = new TextBlock
        {
            Text = $"What {_theirName} owns and wears in multiplayer", Foreground = Dim, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { back, words } };
        Grid.SetColumn(words, 1);
        if (_w.Api.Accounts.AmAdmin)
        {
            var admin = LinkButton("Admin  ▾");
            admin.Foreground = Text;
            var menu = new MenuFlyout();
            menu.Items.Add(Panels.Item($"Give {_theirName} everything", () => Everything(true)));
            menu.Items.Add(Panels.Item("Take everything away", () => Everything(false)));
            admin.Flyout = menu;
            ToolTip.SetTip(admin, "Pick an item to give it or take it away, or do all of them");
            Grid.SetColumn(admin, 2);
            grid.Children.Add(admin);
        }
        return new Border { BorderBrush = Plain, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 8), Child = grid };
    }

    // ── presets ─────────────────────────────────────────────────────────────────────────────

    internal static TextBox Field(double width, int longest)
    {
        var t = new TextBox { Width = width, FontSize = 12.5, MaxLength = longest, Padding = new Thickness(8, 5), MinHeight = 0, CornerRadius = new CornerRadius(5), VerticalContentAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Background = Brush.Parse("#0FFFFFFF"), Foreground = Text, BorderBrush = Brush.Parse("#26FFFFFF"), BorderThickness = new Thickness(1) };
        foreach (var k in new[] { "TextControlBackgroundFocused", "TextControlBackgroundPointerOver" }) t.Resources[k] = Brush.Parse("#1AFFFFFF");
        foreach (var k in new[] { "TextControlForegroundFocused", "TextControlForegroundPointerOver" }) t.Resources[k] = Brushes.White;
        t.Resources["TextControlBorderBrushFocused"] = Brush.Parse("#8BD968");
        return t;
    }

    static Button LinkButton(string text) => new() { Content = text, FontSize = 12, Padding = new Thickness(0, 2), MinHeight = 0, Background = Brushes.Transparent, Foreground = Dim, BorderThickness = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center };

    internal static Button Green(string text)
    {
        var b = new Button { Content = text, FontSize = 12.5, FontWeight = FontWeight.SemiBold, Padding = new Thickness(12, 5), CornerRadius = new CornerRadius(5), MinHeight = 0, Background = Brush.Parse("#276B0D"), Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand) };
        foreach (var k in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed" }) b.Resources[k] = Brush.Parse("#338A12");
        foreach (var k in new[] { "ButtonForegroundPointerOver", "ButtonForegroundPressed" }) b.Resources[k] = Brushes.White;
        return b;
    }

    /// <summary>The preset that is shown: its colour and its name, to change.</summary>
    Control Editor()
    {
        ToolTip.SetTip(_code, "The color's code, if you know it");
        _picker.Picked += (c, done) => Try($"#{c.R:X2}{c.G:X2}{c.B:X2}", done);
        // ⚠ a box says it changed a moment after it did, also when it was filled in from here
        _code.TextChanged += (_, _) =>
        {
            var t = "#" + (_code.Text ?? "").Trim().TrimStart('#').ToUpperInvariant();
            if (_shown.Preset && t != Seen(_which) && t.Length == 7 && t[1..].All(Uri.IsHexDigit)) Try(t, true);
        };
        _called.TextChanged += (_, _) =>
        {
            var t = (_called.Text ?? "").Trim();
            if (!_shown.Preset || (t == _shown.Name && !_typed)) return;
            _typed = true;
            _saveName.Stop(); _saveName.Start();
            if (t.Length > 0 && _tileList.FirstOrDefault(x => x.Skin.Id == _shown.Id) is { } tile) _name.Text = tile.Label.Text = t;
        };
        _saveName.Tick += (_, _) => SaveName();
        // (a name that was emptied is the one it had)
        void Done() { SaveName(); if (_shown.Preset) _called.Text = _shown.Name; }
        _called.LostFocus += (_, _) => Done();
        _called.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Done(); e.Handled = true; } };
        _editor.DetachedFromVisualTree += (_, _) => { SaveName(); _unsure.Stop(); };

        foreach (var k in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed" }) _delete.Resources[k] = Brushes.Transparent;
        foreach (var k in new[] { "ButtonForegroundPointerOver", "ButtonForegroundPressed" }) _delete.Resources[k] = Brush.Parse("#FF8A80");
        _delete.Click += (_, _) => { if (_unsure.IsEnabled) Delete(_shown); else { _unsure.Start(); _delete.Content = "Click again to delete it"; _delete.Foreground = Brush.Parse("#FF8A80"); } };
        _unsure.Tick += (_, _) => Sure();
        Sure();

        foreach (var k in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed" }) _own.Resources[k] = Brushes.Transparent;
        foreach (var k in new[] { "ButtonForegroundPointerOver", "ButtonForegroundPressed" }) _own.Resources[k] = Brushes.White;
        ToolTip.SetTip(_own, "The color it has in the game");
        _own.Click += (_, _) => { Set(_which, "", true); Colour(); };
        // ⚠ Click, not "it changed": that also comes when it is set from here
        _hides.Click += (_, _) =>
        {
            int i = Array.FindIndex(Kind.Colours, c => c.Hides);
            if (i < 0) return;
            var bare = Presets.Bare(Presets.Read(Kind, _shown.Print)[i]);
            Set(i, _hides.IsChecked == true ? bare : "-" + bare, true);
            Colour();
        };

        _keepIt.Click += (_, _) => Add();

        static TextBlock Word(string text) => new() { Text = text, Foreground = Text, FontSize = 12.5, FontWeight = FontWeight.SemiBold };
        var side = new StackPanel { Margin = new Thickness(20, 0, 0, 0), Spacing = 5, Children = { Word("Name"), _called, new Panel { Children = { _colourOf, _colours } }, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { _code, _own, _keepIt, _delete } } } };
        ((Control)side.Children[2]).Margin = new Thickness(0, 4, 0, 0);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { _picker, side } };
        _picker.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(side, 1);
        return grid;
    }

    void Sure() { _unsure.Stop(); _delete.Content = "Delete preset"; _delete.Foreground = Dim; }

    /// <summary>Put a preset in the panel.</summary>
    void Edit(SkinRow s)
    {
        Sure();
        _which = 0;
        _called.Text = s.Name;
        Colour();
        // (the one to try colours on has no name; it can be saved, and it cannot be deleted)
        var side = (StackPanel)_called.Parent!;
        side.Children[0].IsVisible = _called.IsVisible = _delete.IsVisible = !s.Custom;
        _keepIt.IsVisible = s.Custom;
    }

    /// <summary>What the preset that is shown is of.</summary>
    PresetKind Kind => Presets.Of(_shown.Part)!;

    /// <summary>The colour one of its things has now, whether somebody picked it or it is the game's own.</summary>
    string Seen(int which) => Presets.Bare(Presets.Read(Kind, _shown.Print)[which]) is { Length: > 0 } c ? c : Kind.Colours[which].Own;

    /// <summary>Put the colour that is being changed in the panel.</summary>
    void Colour()
    {
        var c = Seen(_which);
        _picker.Colour = Color.Parse(c);
        _code.Text = c;
        Swatches();
    }

    /// <summary>The colours there are to change: one is a word, several are to pick from.</summary>
    void Swatches()
    {
        var all = Presets.Read(Kind, _shown.Print);
        bool several = all.Length > 1;
        _colourOf.Text = Kind.Colours[0].Name + " color";
        _colourOf.IsVisible = !several; _colours.IsVisible = several;
        _own.IsVisible = several && Presets.Bare(all[_which]).Length > 0;
        _colours.Children.Clear();
        if (!several) return;
        for (int i = 0; i < all.Length; i++)
        {
            int at = i;
            bool on = i == _which, hidden = Presets.Hidden(all[i]);
            var box = new Border
            {
                Background = on ? BackLit : Back, BorderBrush = on ? Lit : Plain, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 4, 9, 4),
                Cursor = new Cursor(StandardCursorType.Hand), Opacity = hidden ? 0.5 : 1,
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
                {
                    new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = Brush.Parse(Seen(i)), BorderBrush = Brush.Parse("#40FFFFFF"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = Kind.Colours[i].Name, Foreground = on ? Brushes.White : Text, FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                } },
            };
            box.PointerPressed += (_, e) => { if (e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) { _which = at; Colour(); } };
            _colours.Children.Add(box);
        }
        if (Array.FindIndex(Kind.Colours, c => c.Hides) is var h && h < 0) return;
        _hides.Content = "Show " + Kind.Colours[h].Name.ToLowerInvariant();
        _hides.IsChecked = !Presets.Hidden(all[h]);
        _colours.Children.Add(_hides);
    }

    /// <summary>Another preset (in the colour that was just tried, if one was), with its name ready to be typed over.</summary>
    void Add()
    {
        SaveName();
        try { _shown = _inv.AddPreset(_part, _shown.Custom ? _shown.Print : null); }
        catch (Exception e) { _w.SetStatus("The preset could not be made: " + e.Message); return; }
        _editor.IsVisible = false;          // (so that Show fills it in)
        Tiles();
        _w.SetStatus($"{_shown.Name} added. Pick its color, then double-click it to wear it.");
        Dispatcher.UIThread.Post(() =>
        {
            _tileList.FirstOrDefault(t => t.Skin.Id == _shown.Id)?.Box.BringIntoView();
            _called.Focus(); _called.SelectAll();
        }, DispatcherPriority.Background);
    }

    void Delete(SkinRow gone)
    {
        if (gone.Id == _shown.Id) { _saveName.Stop(); _typed = false; } else SaveName();
        Sure();
        bool worn = WornOf(_part).Id == gone.Id;
        try { _inv.DeletePreset(gone.Id); }
        catch (Exception e) { _w.SetStatus("The preset could not be deleted: " + e.Message); return; }
        if (gone.Id == _shown.Id) _shown = WornOf(_part);
        Tiles();
        if (worn) Filters();
        _w.SetStatus($"{gone.Name} deleted." + (worn && _w.LiveUpdate() ? " Changing it in the game…" : ""));
    }

    void SaveName()
    {
        _saveName.Stop();
        if (!_typed) return;
        _typed = false;
        if ((_called.Text ?? "").Trim() is { Length: > 0 } name && name != _shown.Name) Change(name, null);
        else Named();
    }

    /// <summary>Show it in another colour; once the mouse has let go, that is its colour.</summary>
    void Try(string colour, bool done)
    {
        if (!_shown.Preset) return;
        Set(_which, colour, done);
        if (!string.Equals(_code.Text, colour, StringComparison.OrdinalIgnoreCase)) _code.Text = colour;
        if (!string.Equals($"#{_picker.Colour.R:X2}{_picker.Colour.G:X2}{_picker.Colour.B:X2}", colour, StringComparison.OrdinalIgnoreCase)) _picker.Colour = Color.Parse(colour);
        Swatches();
    }

    /// <summary>One of its colours is another now (see <see cref="Presets.Read"/>); for good, or only while the mouse is down.</summary>
    void Set(int which, string colour, bool done)
    {
        var all = Presets.Read(Kind, _shown.Print);
        all[which] = colour;
        var to = Presets.Write(all);
        bool other = to != _shown.Print;
        _shown = _shown with { Print = to };
        if (other) Redraw();
        if (done) Change(null, to);
    }

    /// <summary>Keep a preset's new name or colour, and show it wherever it can be seen.</summary>
    void Change(string? name, string? colour)
    {
        SkinRow? now;
        try { now = _inv.ChangePreset(_shown.Id, name, colour); }
        catch (Exception e) { _w.SetStatus("The preset could not be saved: " + e.Message); return; }
        if (now is null) return;
        // (its name may still be being typed, and its colour still being picked)
        _shown = _shown with { Name = now.Name };
        if (colour is not null) _shown = now;
        Named();
        if (_tileList.FirstOrDefault(t => t.Skin.Id == now.Id) is { } tile)
        {
            tile.Skin = now;
            if (colour is not null) _ = Fill(tile.Pic, now.Part, now, 112, 104);
        }
        if (colour is null || WornOf(now.Part).Id != now.Id) return;
        Filters();               // it is on: the picture up there changes too
        _w.SetStatus($"{now.Name} changed." + (_w.LiveUpdate() ? " Changing it in the game…" : " Press Launch to see it in the game."));
    }

    void Named()
    {
        if (_tileList.FirstOrDefault(t => t.Skin.Id == _shown.Id) is { } tile) tile.Label.Text = _shown.Name;
        Mark();
    }

    // ── the big picture ─────────────────────────────────────────────────────────────────────
    void Turning()
    {
        _stage.PointerPressed += (_, e) => { _dragging = true; _from = e.GetPosition(_stage); e.Pointer.Capture(_stage); };
        _stage.PointerMoved += (_, e) =>
        {
            if (!_dragging) return;
            var now = e.GetPosition(_stage);
            _turn += (float)(now.X - _from.X) * 0.013f;
            _from = now;
            Draw();
        };
        _stage.PointerReleased += (_, e) => { _dragging = false; e.Pointer.Capture(null); Draw(); };
        _stage.PointerCaptureLost += (_, _) => _dragging = false;
        _stage.SizeChanged += (_, _) => Draw();
    }

    /// <summary>Draw the big picture, off the window's thread; a turn that comes meanwhile is drawn right after.</summary>
    void Draw()
    {
        if (_scene is not { } scene) { _big.Source = null; return; }
        double scale = TopLevel.GetTopLevel(_stage)?.RenderScaling ?? 1;
        int w = (int)(_stage.Bounds.Width * scale), h = (int)(_stage.Bounds.Height * scale);
        if (w < 20 || h < 20) return;
        if (_drawing) { _again = true; return; }
        _drawing = true;
        float turn = _turn; int ss = _dragging ? 1 : 2;
        _ = Task.Run(() =>
        {
            Rgba? img = null;
            try { img = scene.Draw(w, h, turn, ss); } catch { }
            Dispatcher.UIThread.Post(() =>
            {
                _drawing = false;
                if (img is not null && ReferenceEquals(scene, _scene)) _big.Source = ToBitmap(img);
                if (_again || !ReferenceEquals(scene, _scene)) { _again = false; Draw(); }
            });
        });
    }

    /// <summary>Put a skin's picture in an image, drawn in the background the first time.</summary>
    async Task Fill(Image into, string part, SkinRow skin, int w, int h)
    {
        double scale = Math.Max(1, _w.RenderScaling);
        // a ninja's picture has everything else they wear in it too
        var key = $"{skin.Id}:{skin.Added.Ticks}:{w}x{h}@{scale}" + (skin.Preset ? skin.Print : "");
        if (NinjaParts.Part(part)!.Kind == "ninja" || NinjaParts.Part(part)!.Slots.Length == 0)
            key += string.Join(",", NinjaParts.NinjaOf(part).Parts.Where(p => p.Key != part).Select(p => WornOf(p.Key)).Select(w => w.Preset ? w.Id + w.Print : w.Id));
        if (_pics.TryGetValue(key, out var had)) { into.Source = had; return; }
        var by = WornBy;
        var img = await Task.Run(() => { try { return _inv.Show(part, skin, by)?.Draw((int)(w * scale), (int)(h * scale), 0, 3); } catch { return null; } });
        if (img is null) return;
        if (_pics.Count > 200) _pics.Clear();
        into.Source = _pics[key] = ToBitmap(img);
    }

    static Bitmap ToBitmap(Rgba img)
    {
        var b = new WriteableBitmap(new PixelSize(img.Width, img.Height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var f = b.Lock();
        for (int y = 0; y < img.Height; y++) Marshal.Copy(img.Pixels, y * img.Width * 4, f.Address + y * f.RowBytes, img.Width * 4);
        return b;
    }
}
