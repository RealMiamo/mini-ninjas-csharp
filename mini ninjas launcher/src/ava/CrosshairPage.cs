using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MiniNinjas.Launcher.Skins;

namespace MiniNinjas.Ava;

/// <summary>
/// The crosshair maker, in the Inventory under each ninja: a global crosshair for everybody, and for each
/// ninja the choice of that one or their own.
/// </summary>
/// <remarks>
/// As the author asked for it (2026-12-11): "a global crosshair that lets me change crosshair then for each ninja i can
/// choose between global or custom. add a crosshair maker". Every change is kept at once and written for the
/// in-game console (<see cref="Crosshairs.Write"/>), so a game that is running changes over too.
/// <para>
/// The ninja on Global changes the global one; on Custom, their own.
/// </para>
/// </remarks>
internal sealed class CrosshairPage
{
    readonly MainWindow _w;
    readonly Crosshairs _all;
    readonly Action _changed;                   // the pictures up in the strip
    string _ninja = "hiro";
    string _look = Crosshair.Game;              // whatever is being made: Whose(_ninja)'s
    // ⚠ NOTHING IS SAVED BEFORE THE PAGE HAS SHOWN ONE. Show saves the one it leaves first, and the first time that was
    // this "game" above: every launcher start put the game's own crosshair over the one picked (the author 2026-12-21: "i want
    // the crosshair selected too be saved even after launcher closes"; skins.db ended on aim global = game).
    bool _shown;
    static byte[]? _game;                       // the game's own picture
    static bool _gameAsked;

    readonly WrapPanel _tiles = new() { Margin = new Thickness(12, 0, 4, 4) };
    sealed class TileBox { public required Border Box; public required Func<string> Look; public required Image Pic; public required string Name; }
    readonly List<TileBox> _tileList = [];
    readonly TextBlock _title = new(), _hint = new();
    readonly Button _keep = Inventory.Green("Save crosshair");
    readonly Grid _maker = new() { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), Margin = new Thickness(16, 6, 16, 14) };
    readonly List<Action> _fill = [];           // put the numbers of the one that is shown in the controls
    bool _filling;
    readonly ColourPicker _picker = new() { Width = 200, Height = 104 };
    readonly TextBox _code = Inventory.Field(90, 7);
    readonly WrapPanel _chips = new() { Width = 210 };
    int _which;
    readonly Image _big = new() { Stretch = Stretch.Uniform, Width = 192, Height = 192, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _switch = new() { Margin = new Thickness(12, 10, 12, 4) };
    readonly TextBlock _name = new(), _state = new();
    readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(250) };

    static readonly IBrush Plain = Brush.Parse("#12FFFFFF"), Lit = Brush.Parse("#B3FFFFFF"), Worn = Brush.Parse("#62B83C"),
        Back = Brush.Parse("#33000000"), BackLit = Brush.Parse("#24FFFFFF"), Dim = Brush.Parse("#73FFFFFF"), Text = Brush.Parse("#E0FFFFFF");

    /// <summary>The colours there are: of the lines, the dot, the circle and the line round them.</summary>
    static readonly (string Name, Func<Crosshair, string> Get, Func<Crosshair, string, Crosshair> Set)[] Colours =
    [
        ("Lines", c => c.LineColour, (c, v) => c with { LineColour = v }),
        ("Dot", c => c.DotColour, (c, v) => c with { DotColour = v }),
        ("Circle", c => c.RingColour, (c, v) => c with { RingColour = v }),
        ("Outline", c => c.EdgeColour, (c, v) => c with { EdgeColour = v }),
    ];

    public Control View { get; }

    public CrosshairPage(MainWindow w, Crosshairs all, Action changed)
    {
        _w = w; _all = all; _changed = changed;
        View = Build();
        _save.Tick += (_, _) => Save();
        View.DetachedFromVisualTree += (_, _) => Save();
        LoadGame();
    }

    Crosshair Now => Crosshair.Read(_look) ?? new Crosshair();
    bool Game => Crosshair.Read(_look) is null;

    // ── the page ────────────────────────────────────────────────────────────────────────────

    Control Build()
    {
        _title.Foreground = Text; _title.FontSize = 14; _title.FontWeight = FontWeight.SemiBold; _title.VerticalAlignment = VerticalAlignment.Center;
        _hint.Foreground = Dim; _hint.FontSize = 11.5; _hint.Margin = new Thickness(8, 2, 0, 0); _hint.VerticalAlignment = VerticalAlignment.Center; _hint.TextTrimming = TextTrimming.CharacterEllipsis;
        _keep.Click += (_, _) => KeepIt();
        ToolTip.SetTip(_keep, "Keep this one under a name, to come back to");
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), MinHeight = 28, Margin = new Thickness(16, 9, 16, 5), Children = { _title, _hint, _keep } };
        Grid.SetColumn(_hint, 1); Grid.SetColumn(_keep, 2);

        Maker();
        var makerBox = new Border { BorderBrush = Plain, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 6, 0, 0), Child = _maker };
        var left = new StackPanel { Children = { head, _tiles, makerBox } };

        // the one that is on, big, over the game
        _name.Foreground = Brushes.White; _name.FontSize = 16; _name.FontWeight = FontWeight.Bold; _name.TextAlignment = TextAlignment.Center; _name.TextTrimming = TextTrimming.CharacterEllipsis;
        _state.FontSize = 12; _state.TextAlignment = TextAlignment.Center; _state.Margin = new Thickness(0, 5, 0, 0); _state.TextWrapping = TextWrapping.Wrap; _state.Foreground = Brush.Parse("#A6FFFFFF");
        var words = new StackPanel { Margin = new Thickness(12, 8, 12, 12), Children = { _name, _state } };
        var stage = new Panel { ClipToBounds = true };
        if (_w.Scenery is { } wall) stage.Children.Add(new Image { Source = wall, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        stage.Children.Add(_big);
        var stageBox = new Border { Margin = new Thickness(12, 6, 12, 0), CornerRadius = new CornerRadius(8), ClipToBounds = true, BorderBrush = Plain, BorderThickness = new Thickness(1), Child = stage };
        ToolTip.SetTip(stageBox, "How it looks over the game");
        ToolTip.SetShowDelay(stageBox, 900);
        var right = new DockPanel();
        DockPanel.SetDock(_switch, Dock.Top);
        right.Children.Add(_switch);
        DockPanel.SetDock(words, Dock.Bottom);
        right.Children.Add(words);
        right.Children.Add(stageBox);

        var main = new Grid { ColumnDefinitions = new ColumnDefinitions("*,290") };
        main.Children.Add(Panels.Scroll(left));
        var rightBox = new Border { BorderBrush = Plain, BorderThickness = new Thickness(1, 0, 0, 0), Background = Brush.Parse("#1F000000"), Child = right };
        Grid.SetColumn(rightBox, 1);
        main.Children.Add(rightBox);
        return main;
    }

    /// <summary>Show <paramref name="ninja"/>'s crosshair.</summary>
    public void Show(string ninja)
    {
        Save();
        _ninja = ninja;
        _look = _all.Look(_all.Whose(ninja));
        _shown = true;
        Switch();
        Tiles();
        Fill();
    }

    /// <summary>Global | Custom: whose crosshair this ninja aims with.</summary>
    void Switch()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        var who = NinjaParts.Ninja(_ninja)?.Name ?? _ninja;
        foreach (bool own in new[] { false, true })
        {
            bool on = _all.Own(_ninja) == own;
            var half = new Border
            {
                Background = on ? BackLit : Brushes.Transparent, BorderBrush = on ? Lit : Brushes.Transparent, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(0, 6), Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock { Text = own ? "Custom" : "Global", Foreground = on ? Brushes.White : Dim, FontSize = 12, FontWeight = on ? FontWeight.Bold : FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
            };
            half.PointerEntered += (_, _) => { if (!on) half.Background = Plain; };
            half.PointerExited += (_, _) => { if (!on) half.Background = Brushes.Transparent; };
            half.PointerPressed += (_, e) => { if (!on && e.GetCurrentPoint(half).Properties.IsLeftButtonPressed) Own(own); };
            ToolTip.SetTip(half, own ? $"{who} gets a crosshair of their own" : "The same crosshair as every ninja on Global");
            ToolTip.SetShowDelay(half, 900);
            Grid.SetColumn(half, own ? 1 : 0);
            row.Children.Add(half);
        }
        _switch.Background = Back; _switch.BorderBrush = Plain; _switch.BorderThickness = new Thickness(1); _switch.CornerRadius = new CornerRadius(8); _switch.Padding = new Thickness(2);
        _switch.Child = row;
    }

    void Own(bool own)
    {
        Save();
        try { _all.SetOwn(_ninja, own); }
        catch (Exception e) { _w.SetStatus("That could not be changed: " + e.Message); return; }
        _w.Api.WriteCrosshairs();
        // ⚠ before Show: it keeps what is on the page, and that is the other one's
        _look = _all.Look(_all.Whose(_ninja));
        var who = NinjaParts.Ninja(_ninja)?.Name ?? _ninja;
        _w.SetStatus(own ? $"{who} has their own crosshair now. Make it here." : $"{who} uses the global crosshair again.");
        Show(_ninja);
        _changed();
    }

    // ── what to start from ──────────────────────────────────────────────────────────────────

    /// <summary>The game's own, the styles (in the colours of the one being made), and the ones kept.</summary>
    void Tiles()
    {
        var who = NinjaParts.Ninja(_ninja)?.Name ?? _ninja;
        bool own = _all.Own(_ninja);
        _title.Text = own ? $"{who}'s crosshair" : "Global crosshair";
        _hint.Text = own ? $"only {who} uses this one" : "every ninja on Global uses this one";
        _tiles.Children.Clear(); _tileList.Clear();
        _tiles.Children.Add(Tile("Game's own", () => Crosshair.Game, null));
        foreach (var (name, look) in Crosshair.Styles) _tiles.Children.Add(Tile(name, () => InMyColours(look).ToString(), null));
        foreach (var k in _all.Kept()) _tiles.Children.Add(Tile(k.Name, () => k.Look, k));
        Mark();
    }

    /// <summary>A style in the colours of the one being made, so picking it only changes the shape.</summary>
    Crosshair InMyColours(Crosshair style) =>
        Game ? style : Now is var c ? style with { LineColour = c.LineColour, DotColour = c.DotColour, RingColour = c.RingColour, EdgeColour = c.EdgeColour, Solid = c.Solid } : style;

    Border Tile(string name, Func<string> look, CrosshairRow? kept)
    {
        var pic = new Image { Width = 64, Height = 64, Stretch = Stretch.Uniform };
        var label = new TextBlock { Text = name, Foreground = Text, FontSize = 11.5, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 3, 2, 0) };
        var box = new Border
        {
            Width = 84, Margin = new Thickness(0, 0, 8, 8), CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(2), Background = Back, BorderBrush = Plain,
            Padding = new Thickness(4), Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel { Children = { new Border { Background = Brush.Parse("#59000000"), CornerRadius = new CornerRadius(5), Child = pic }, label } },
        };
        var t = new TileBox { Box = box, Look = look, Pic = pic, Name = name };
        Picture(pic, look(), 64);
        ToolTip.SetTip(box, kept is not null ? $"{name}. Right-click it to rename or delete it." : name == "Game's own" ? "The crosshair the game has (or the one a texture pack gives it)" : $"{name}, in your colors");
        ToolTip.SetShowDelay(box, 900);
        if (kept is not null)
        {
            var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
            menu.Items.Add(Panels.Item("Rename", () => Rename(kept, box)));
            menu.Items.Add(Panels.Item("Delete", () => Forget(kept)));
            box.ContextFlyout = menu;
        }
        box.PointerEntered += (_, _) => { if (box.Background != BackLit) box.Background = Brush.Parse("#1AFFFFFF"); };
        box.PointerExited += (_, _) => Mark();
        box.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed) return;
            Change(t.Look(), now: true);
            Fill();
            Repaint();              // (the styles are in its colours)
        };
        _tileList.Add(t);
        return box;
    }

    /// <summary>The tile that is the one being made is lit; the big picture and its name.</summary>
    void Mark()
    {
        foreach (var t in _tileList)
        {
            bool on = t.Look() == _look;
            t.Box.BorderBrush = on ? Worn : Plain;
            t.Box.Background = on ? BackLit : Back;
        }
        var who = NinjaParts.Ninja(_ninja)?.Name ?? _ninja;
        // (a kept one says more than the style it happens to be)
        _name.Text = _tileList.LastOrDefault(t => t.Look() == _look)?.Name ?? "Made by you";
        _state.Text = _all.Own(_ninja) ? $"Only {who} aims with this one." : $"{who} aims with the global crosshair.";
        Picture(_big, _look, 192);
    }

    void KeepIt()
    {
        Save();
        CrosshairRow k;
        try { k = _all.Keep(_look); }
        catch (Exception e) { _w.SetStatus("It could not be kept: " + e.Message); return; }
        Tiles();
        _w.SetStatus($"Kept as {k.Name}. Right-click it to give it a name.");
    }

    void Rename(CrosshairRow k, Border box)
    {
        var field = Inventory.Field(170, 24);
        field.Text = k.Name;
        var fly = new Flyout { Content = field, Placement = PlacementMode.Bottom };
        bool done = false;
        void Done()
        {
            if (done) return;
            done = true;
            try { _all.Rename(k.Id, field.Text ?? ""); } catch (Exception e) { _w.SetStatus("It could not be renamed: " + e.Message); }
            fly.Hide();
            Tiles();
        }
        field.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Done(); e.Handled = true; } else if (e.Key == Key.Escape) { done = true; fly.Hide(); } };
        fly.Closed += (_, _) => Done();
        fly.ShowAt(box);
        Dispatcher.UIThread.Post(() => { field.Focus(); field.SelectAll(); }, DispatcherPriority.Background);
    }

    void Forget(CrosshairRow k)
    {
        try { _all.Forget(k.Id); }
        catch (Exception e) { _w.SetStatus("It could not be deleted: " + e.Message); return; }
        Tiles();
        _w.SetStatus($"{k.Name} deleted.");
    }

    // ── the maker ───────────────────────────────────────────────────────────────────────────

    void Maker()
    {
        // green like the rest of the page
        foreach (var k in new[] { "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed" }) _maker.Resources[k] = Brush.Parse("#62B83C");
        foreach (var k in new[] { "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed" }) _maker.Resources[k] = Brush.Parse("#E8FFFFFF");
        foreach (var k in new[] { "SliderTrackFill", "SliderTrackFillPointerOver", "SliderTrackFillPressed" }) _maker.Resources[k] = Brush.Parse("#2EFFFFFF");
        foreach (var k in new[] { "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundFillCheckedPressed",
                                  "CheckBoxCheckBackgroundStrokeChecked", "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPressed" })
            _maker.Resources[k] = Brush.Parse("#4E9A2E");

        var lines = new StackPanel { Spacing = 0, Margin = new Thickness(0, 0, 14, 0) };
        var ticks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 0, 0, 2) };
        ticks.Children.Add(Tick("Lines", c => c.Lines, (c, v) => c with { Lines = v }));
        ticks.Children.Add(Tick("Line on top", c => c.Top, (c, v) => c with { Top = v }));
        lines.Children.Add(ticks);
        lines.Children.Add(Range("Length", 1, Crosshair.Reach, "", c => c.Length, (c, v) => c with { Length = v }));
        lines.Children.Add(Range("Thickness", 1, 20, "", c => c.Thick, (c, v) => c with { Thick = v }));
        lines.Children.Add(Range("Gap", 0, Crosshair.Reach, "", c => c.Gap, (c, v) => c with { Gap = v }));
        lines.Children.Add(Range("Turn", 0, 90, "°", c => c.Turn, (c, v) => c with { Turn = v }));

        var rest = new StackPanel { Spacing = 0, Margin = new Thickness(0, 0, 14, 0) };
        rest.Children.Add(Range("Dot", 0, 30, "", c => c.Dot, (c, v) => c with { Dot = v }, "0 is no dot"));
        rest.Children.Add(Range("Circle", 0, Crosshair.Reach, "", c => c.Ring, (c, v) => c with { Ring = v }, "How big the circle is; 0 is no circle"));
        rest.Children.Add(Range("Circle line", 1, 20, "", c => c.RingThick, (c, v) => c with { RingThick = v }, "How thick the circle is"));
        rest.Children.Add(Range("Outline", 0, 6, "", c => c.Edge, (c, v) => c with { Edge = v }, "A line round all of it, so it shows on anything; 0 is none"));
        rest.Children.Add(Range("Opacity", 5, 100, "%", c => c.Solid, (c, v) => c with { Solid = v }, "How much you can see through it"));

        // the colours
        ToolTip.SetTip(_code, "The color's code, if you know it");
        _picker.Picked += (c, done) => Paint($"#{c.R:X2}{c.G:X2}{c.B:X2}", done);
        _code.TextChanged += (_, _) =>
        {
            if (_filling) return;
            var t = "#" + (_code.Text ?? "").Trim().TrimStart('#').ToUpperInvariant();
            if (!Game && t != Colours[_which].Get(Now) && t.Length == 7 && t[1..].All(Uri.IsHexDigit)) Paint(t, true);
        };
        var colours = new StackPanel { Spacing = 6, Children = { _chips, _picker, _code } };
        _picker.HorizontalAlignment = HorizontalAlignment.Left;

        _maker.Children.Add(lines);
        Grid.SetColumn(rest, 1); _maker.Children.Add(rest);
        Grid.SetColumn(colours, 2); _maker.Children.Add(colours);
    }

    CheckBox Tick(string text, Func<Crosshair, bool> get, Func<Crosshair, bool, Crosshair> set)
    {
        var box = new CheckBox { Content = text, Foreground = Text, FontSize = 12, MinHeight = 0 };
        box.Click += (_, _) => { if (!Game) { Change(set(Now, box.IsChecked == true).ToString()); Fill(); } };
        _fill.Add(() => box.IsChecked = get(Now));
        return box;
    }

    Control Range(string text, float least, float most, string unit, Func<Crosshair, float> get, Func<Crosshair, float, Crosshair> set, string? tip = null)
    {
        var label = new TextBlock { Text = text, Foreground = Text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var value = new TextBlock { Foreground = Dim, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        var slider = new Slider { Minimum = least, Maximum = most, SmallChange = 1, LargeChange = 5, TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center, MinWidth = 60 };
        slider.ValueChanged += (_, e) =>
        {
            value.Text = $"{e.NewValue:0}{unit}";
            if (_filling || Game) return;
            Change(set(Now, (float)e.NewValue).ToString());
        };
        _fill.Add(() => { slider.Value = Math.Clamp(get(Now), least, most); value.Text = $"{slider.Value:0}{unit}"; });
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("72,*,34"), Height = 30, Children = { label, slider, value } };
        Grid.SetColumn(slider, 1); Grid.SetColumn(value, 2);
        if (tip is not null) { ToolTip.SetTip(label, tip); ToolTip.SetShowDelay(label, 700); }
        return row;
    }

    /// <summary>Put the numbers of the one being made in the controls (the game's own has none to change).</summary>
    void Fill()
    {
        _filling = true;
        try
        {
            foreach (var f in _fill) f();
            _maker.IsEnabled = !Game;
            _maker.Opacity = Game ? 0.45 : 1;
            ToolTip.SetTip(_maker, Game ? "Pick a style above to make your own" : null);
            Colour();
        }
        finally { _filling = false; }
    }

    /// <summary>Put the colour that is being changed in the picker, and the ones there are to pick from.</summary>
    void Colour()
    {
        var c = Colours[_which].Get(Now);
        bool was = _filling;
        _filling = true;
        _picker.Colour = Color.Parse(c);
        _code.Text = c;
        _filling = was;
        _chips.Children.Clear();
        for (int i = 0; i < Colours.Length; i++)
        {
            int at = i;
            bool on = i == _which;
            var chip = new Border
            {
                Background = on ? BackLit : Back, BorderBrush = on ? Lit : Plain, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 4, 9, 4),
                Margin = new Thickness(0, 0, 6, 6), Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
                {
                    new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = Brush.Parse(Colours[i].Get(Now)), BorderBrush = Brush.Parse("#40FFFFFF"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = Colours[i].Name, Foreground = on ? Brushes.White : Text, FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                } },
            };
            chip.PointerPressed += (_, e) => { if (e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) { _which = at; Colour(); } };
            _chips.Children.Add(chip);
        }
    }

    /// <summary>The colour being changed is another one now; once the mouse lets go the styles show it too.</summary>
    void Paint(string colour, bool done)
    {
        if (_filling || Game) return;
        Change(Colours[_which].Set(Now, colour).ToString(), now: done);
        if (!done) return;
        Colour();
        Repaint();
    }

    /// <summary>Draw the tiles again: the styles are in the colours of the one being made.</summary>
    void Repaint()
    {
        foreach (var t in _tileList) Picture(t.Pic, t.Look(), 64);
        Mark();
    }

    // ── keeping it ──────────────────────────────────────────────────────────────────────────

    /// <summary>It is another one now: shown at once, kept a moment later (a slider sends a lot of them).</summary>
    void Change(string look, bool now = false)
    {
        if (look == _look && !now) return;
        _look = look;
        Mark();
        _save.Stop();
        if (now) Save(); else _save.Start();
    }

    void Save()
    {
        _save.Stop();
        if (!_shown) return;
        var whose = _all.Whose(_ninja);
        try
        {
            if (_all.Look(whose) == _look) return;
            _all.Set(whose, _look);
        }
        catch (Exception e) { _w.SetStatus("The crosshair could not be saved: " + e.Message); return; }
        _w.Api.WriteCrosshairs();
        _changed();
    }

    // ── pictures ────────────────────────────────────────────────────────────────────────────

    /// <summary>The game's own picture, read out of the game the first time (it takes a moment).</summary>
    void LoadGame()
    {
        if (_game is not null || _gameAsked || _w.GamePath.Length == 0) return;
        _gameAsked = true;
        var (all, game) = (_all, _w.GamePath);
        _ = Task.Run(() =>
        {
            var px = all.GamePicture(game);
            if (px is null) return;
            Dispatcher.UIThread.Post(() => { _game = px; _changed(); if (TopLevel.GetTopLevel(View) is not null) Repaint(); });
        });
    }

    /// <summary>A crosshair in an image <paramref name="size"/> wide: the part of its picture that can have something on it.</summary>
    public static void Picture(Image into, string look, double size)
    {
        double scale = Math.Max(1, (TopLevel.GetTopLevel(into)?.RenderScaling) ?? 1.25);
        // (the middle of the picture: nothing reaches further out)
        int crop = (int)Crosshair.Reach * 2 + 8;
        int times = Math.Clamp((int)Math.Ceiling(size * scale / crop), 1, 4);
        byte[]? px; int side;
        if (Crosshair.Read(look) is { } c) { px = c.Draw(times); side = Crosshair.Side * times; }
        else { px = _game; side = Crosshair.Side; times = 1; }
        if (px is null) { into.Source = null; return; }
        into.Source = Bmp(px, side, crop * times);
    }

    static WriteableBitmap Bmp(byte[] rgba, int side, int crop)
    {
        crop = Math.Min(crop, side);
        int from = (side - crop) / 2;
        var b = new WriteableBitmap(new PixelSize(crop, crop), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var f = b.Lock();
        for (int y = 0; y < crop; y++) Marshal.Copy(rgba, ((from + y) * side + from) * 4, f.Address + y * f.RowBytes, crop * 4);
        return b;
    }
}
