using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The Mod Studio window, laid out like the Python studio: a 48px command bar with the mode pills,
/// three columns (264 | viewport | 320), a status bar, and Settings as a dialog over it all.
/// </summary>
/// <remarks>
/// ⚠ THE BACKEND IS NOT TOUCHED. Every control calls the same <see cref="Api"/> method the page
/// called and reads its answer as JSON -- the two windows can only differ in how they show it.
/// <para>Modes: Model Studio (StudioWindow.Models.cs) and Level Editor (StudioWindow.Level.cs) are
/// real, as are Animation, Audio and Mod Builder; Console is shown as the Python studio has it, marked "soon".</para>
/// </remarks>
public partial class StudioWindow : Window, IStudioHost
{
    readonly Api _api;

    readonly ContentControl _work = new();
    readonly Grid _layers = new();                         // the window and, over it, a dialog
    readonly List<(string Id, Button B)> _modes = [];
    string _mode = "model";
    readonly TextBlock _projName = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
    readonly TextBlock _projState = new() { FontSize = 9.5, LetterSpacing = 1.2, Foreground = Brush.Parse("#9C8C74"), HorizontalAlignment = HorizontalAlignment.Right };
    readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _stViewer = new(), _stLevel = new(), _stSel = new(), _stRight = new();
    Control? _modelView, _levelView;

    public StudioWindow(Api api)
    {
        AvaloniaXamlLoader.Load(this);
        _api = api;
        _api.Host = this;
        Title = "Mini Ninjas Mod Studio " + Api.CurrentVersion;
        // the title bar's and Alt+Tab's picture: the exe's own, carried inside it (no file beside it to lose)
        try { if (typeof(StudioWindow).Assembly.GetManifestResourceStream("logo.ico") is { } ico) Icon = new WindowIcon(ico); } catch { }
        Opened += (_, _) => DarkTitleBar();
        AskOnClose();
        this.FindControl<ContentControl>("Root")!.Content = BuildShell();
        UpdatesAtStart();
        EnsureGameData();
        if (Program.Has("--rebuild-data")) Dispatcher.UIThread.Post(async () => { await Task.Delay(9000); EnsureGameData(force: true); });      // (a test)
        if (Program.Has("--settings")) Dispatcher.UIThread.Post(async () => { await Task.Delay(800); OpenSettings(); await CheckUpdates(quiet: false); });
        ShowMode(Program.Has("--anim") ? "anim" : Program.Has("--audio") ? "audio" : Program.StartLevel || Program.StartEditor || Program.Has("--new-level") ? "level" : "model");
        // test: --fbx-test <folder> [--fbx-pick a;b] [--fbx-archive C09]: list, search, pick and export with nobody at the mouse
        if (Program.Arg("--fbx-test") is { } fbx) Dispatcher.UIThread.Post(async () => { await Task.Delay(1200); await ExportTest(fbx); if (!Program.Has("--stay")) Close(); });
        // test: --audio-test <empty folder> (silent)
        if (Program.Arg("--audio-test") is { } sound) Dispatcher.UIThread.Post(async () => { await Task.Delay(1200); await AudioTest(sound); if (!Program.Has("--stay")) Close(); });
        // test: --audio-swap-test <folder> (silent): new sounds dropped on the game's; files to try in <folder>/in
        if (Program.Arg("--audio-swap-test") is { } swap) Dispatcher.UIThread.Post(async () => { await Task.Delay(1200); await AudioSwapTest(swap); if (!Program.Has("--stay")) Close(); });
        // test: --open-project <file> opens a project the way the toolbar's Open does, from whatever tab is up
        if (Program.Arg("--open-project") is { } op)
            Dispatcher.UIThread.Post(async () =>
            {
                await Task.Delay(1500);
                try
                {
                    bool ok = await OpenProject(op);
                    if (Program.Has("--then-level")) { await Task.Delay(500); ShowMode("level"); await Task.Delay(1500); }
                    // --pal-cat <key> [--pal-search <text>]: a palette tab shown, for screenshots; logs what it lists
                    if (Program.Arg("--pal-cat") is { } pc)
                    {
                        _palCat = pc;
                        foreach (var (ck, cb) in _palChips) cb.Classes.Set("on", ck == pc);
                        if (Program.Arg("--pal-search") is { } ps) _palSearch.Text = ps;
                        EnsureBreakables();
                        for (int w = 0; w < 100 && _brkKinds is null; w++) await Task.Delay(100);
                        if (_palNamed.Count == 0) FillPalette(); else FilterPalette();
                        var names = _palText.ToList();
                        App.Log("pal test", new Exception($"{pc}: {names.Count} tiles: " + string.Join(" | ", names.Take(40))));
                        // --pal-pick <row>: that tile picked (its preview shown), for screenshots
                        if (int.TryParse(Program.Arg("--pal-pick"), out int pick) && pick >= 0 && pick < names.Count)
                        { _pickOverride = pick; await StartPlacingSafe(); ShowTiles(_palText, pick); await Task.Delay(4000); }
                        // --enemy-parts: which pieces each enemy kind's editor model is made of
                        if (Program.Has("--enemy-parts"))
                            foreach (var k in MiniNinjas.Studio.IO.Enemies.Kinds)
                            {
                                var body = EnemyBody(k.Key);
                                if (body is not null && !System.IO.Directory.Exists(System.IO.Path.Combine(Api.AppDir, "game assets", "entities", body))) await Task.Run(() => _api.ImportCatalogue(body));
                                var eps = await Task.Run(() => EnemyParts(k.Key, body));
                                var aj = body is null ? null : JsonNode.Parse(MiniNinjas.Studio.IO.PyStudio.JsonText(System.IO.Path.Combine(Api.AppDir, "game assets", "entities", body, "asset.json")))?["parts"] as JsonArray;
                                string Mat(string g) => int.TryParse(g.Replace("part", ""), out int i) && aj is not null && i < aj.Count ? (aj[i]?["material_name"]?.ToString() ?? "").Split('/')[^1] : "?";
                                App.Log("enemy parts", new Exception($"{k.Key} (body {body}): {eps?.Count ?? 0} pieces: " + string.Join(", ", (eps ?? []).Select(p => $"{p.Group}={Mat(p.Group)}/{p.Pos.Length / 3}v"))));
                            }
                    }
                    App.Log("open-project test", new Exception(ok ? "opened: " + _projLevels.Count + " level(s) [" + string.Join(", ", _projLevels.Select(l => l["name"]?.ToString())) + "], current " + (_levelName ?? "none") + ", " + _level.Count + " pieces" : "refused"));
                }
                catch (Exception e) { App.Log("open-project test", e); }
            });
        // no game yet: Settings first, as the Python studio does
        var s = Call(_api.settings());
        if (s["game_valid"]?.GetValue<bool>() != true) Dispatcher.UIThread.Post(OpenSettings);
    }

    // ── the shell ───────────────────────────────────────────────────────────────────────────

    Control BuildShell()
    {
        // brand: the seal, "Mod Studio", MINI NINJAS
        var seal = new Border
        {
            Child = new TextBlock { Text = "忍", Foreground = Brushes.White, FontWeight = FontWeight.Black, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        seal.Classes.Add("seal");
        var brand = new Border
        {
            BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(0, 0, 16, 0), Margin = new Thickness(0, 0, 18, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    seal,
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new TextBlock { Text = "Mod Studio", FontSize = 14, FontWeight = FontWeight.Bold },
                            new TextBlock { Text = "MINI NINJAS", FontSize = 9.5, LetterSpacing = 2.1, Foreground = Brush.Parse("#9C8C74") },
                        },
                    },
                },
            },
        };

        // the mode pills, in the Python studio's order
        var tray = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (id, text, soon) in new[] { ("model", "Model Studio", false), ("anim", "Animation", false), ("audio", "Audio", false), ("mod", "Mod Builder", false), ("console", "Console", true), ("level", "Level Editor", false) })
        {
            var b = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 7,
                    Children = { new Ellipse { Width = 6, Height = 6, Fill = Brush.Parse("#809C8C74"), VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = text } },
                },
            };
            b.Classes.Add("mode");
            if (soon) { b.Classes.Add("soon"); ToolTip.SetTip(b, "Not in the C# studio yet"); }
            string which = id;
            b.Click += (_, _) => ShowMode(which);
            _modes.Add((id, b));
            tray.Children.Add(b);
        }
        var modes = new Border { Child = tray, VerticalAlignment = VerticalAlignment.Center };
        modes.Classes.Add("modes");

        var proj = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), Children = { _projName, _projState } };
        var ver = new Button { Content = new TextBlock { Text = "v" + Api.CurrentVersion, FontSize = 10 }, Width = double.NaN, Padding = new Thickness(8, 0) };
        ver.Classes.Add("iconbtn");
        ToolTip.SetTip(ver, "Version — click to check for updates");
        ver.Click += (_, _) => OpenSettings();
        _verChip = ver;
        var settings = Tb("⚙  Settings", OpenSettings);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Children = { proj, ver, settings, _actions } };
        var bar = new DockPanel();
        DockPanel.SetDock(brand, Dock.Left); bar.Children.Add(brand);
        DockPanel.SetDock(modes, Dock.Left); bar.Children.Add(modes);
        DockPanel.SetDock(right, Dock.Right); bar.Children.Add(right);
        bar.Children.Add(new Border());
        var top = new Border { Child = bar };
        top.Classes.Add("topbar");

        // the status bar: Viewer / Engine / Level / Selected ... and the mode's own note on the right
        TextBlock K(string t) => new() { Text = t, Foreground = Brush.Parse("#9C8C74"), FontSize = 11, Margin = new Thickness(0, 0, 5, 0) };
        foreach (var t in new[] { _stViewer, _stLevel, _stSel }) { t.FontSize = 11; t.FontWeight = FontWeight.SemiBold; t.Margin = new Thickness(0, 0, 18, 0); }
        _stRight.FontSize = 11; _stRight.Foreground = Brush.Parse("#9C8C74");
        var dot = new Ellipse { Width = 7, Height = 7, Fill = Brush.Parse("#4FA085"), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        var stLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { dot, K("Viewer"), _stViewer, K("Engine"), new TextBlock { Text = "Glacier 1", FontSize = 11, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 18, 0) }, K("Level"), _stLevel, K("Selected"), _stSel },
        };
        var stDock = new DockPanel();
        DockPanel.SetDock(_stRight, Dock.Right); _stRight.VerticalAlignment = VerticalAlignment.Center;
        stDock.Children.Add(_stRight);
        stDock.Children.Add(stLeft);
        var status = new Border { Child = stDock };
        status.Classes.Add("status");
        Status(viewer: "ready", level: "—", selected: "—");

        var main = new DockPanel();
        DockPanel.SetDock(top, Dock.Top); main.Children.Add(top);
        DockPanel.SetDock(status, Dock.Bottom); main.Children.Add(status);
        main.Children.Add(_work);
        _layers.Children.Add(main);
        return _layers;
    }

    /// <summary>A top-bar action button.</summary>
    static Button Tb(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        b.Classes.Add(primary ? "primary" : "sbtn");
        b.Classes.Add("small");
        b.Click += (_, _) => click();
        return b;
    }

    internal void Status(string? viewer = null, string? level = null, string? selected = null, string? right = null)
    {
        if (viewer != null) _stViewer.Text = viewer;
        if (level != null) _stLevel.Text = level;
        if (selected != null) _stSel.Text = selected;
        if (right != null) _stRight.Text = right;
    }

    internal void Project(string name, string state) { _projName.Text = name; _projState.Text = state; }

    void ShowMode(string id)
    {
        if (id is "console") { Toast(Cap(id) + " is not in the C# studio yet — Model Studio, Animation, Audio, Mod Builder and Level Editor are."); return; }
        if (_mode == "audio" && id != "audio") AudioLeft();
        _mode = id;
        foreach (var (mid, b) in _modes) b.Classes.Set("on", mid == id);
        _actions.Children.Clear();
        if (id == "mod")
        {
            _modView ??= BuildModBuilder();
            _work.Content = _modView;
            ModBuilderActivated();
        }
        else if (id == "anim")
        {
            _animView ??= BuildAnim();
            _work.Content = _animView;
            AnimActivated();
        }
        else if (id == "audio")
        {
            _soundView ??= BuildAudio();
            _work.Content = _soundView;
            AudioActivated();
        }
        else if (id == "level")
        {
            _levelView ??= BuildLevel();
            _work.Content = _levelView;
            LevelActivated();
        }
        else
        {
            _modelView ??= BuildModels();
            _work.Content = _modelView;
            ModelsActivated();
        }
    }

    static string Cap(string id) => id switch { "anim" => "Animation", "audio" => "Audio", "mod" => "Mod Builder", "console" => "Console", _ => id };

    // ── shared little pieces ────────────────────────────────────────────────────────────────

    internal static TextBlock Lab(string text, double top = 0) { var t = new TextBlock { Text = text.ToUpperInvariant(), Margin = new Thickness(0, top, 0, 7) }; t.Classes.Add("lab"); return t; }
    internal static TextBlock Hint(string text) { var t = new TextBlock { Text = text }; t.Classes.Add("hint"); return t; }
    internal static Button Sbtn(string text, bool small = true) { var b = new Button { Content = text }; b.Classes.Add("sbtn"); if (small) b.Classes.Add("small"); return b; }
    internal static TextBox Inp(string watermark = "", bool mono = false) { var t = new TextBox { Watermark = watermark }; t.Classes.Add("inp"); if (mono) t.Classes.Add("mono"); return t; }

    internal static void SetHint(TextBlock el, string text, string kind)
    {
        el.Text = text;
        el.Classes.Set("ok", kind == "ok");
        el.Classes.Set("warn", kind == "warn");
        el.Classes.Set("bad", kind == "bad");
    }

    /// <summary>A side column: the Python studio's panel colour, a border on the viewport side.</summary>
    internal static Border Side(Control content, bool left)
    {
        var b = new Border { Child = content, BorderThickness = left ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0) };
        b.Classes.Add("side");
        return b;
    }

    /// <summary>264 | viewport | 320, as the Python studio's .work grid.</summary>
    internal static Grid Columns(Control left, Control centre, Control right)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("264,*,320") };
        g.Children.Add(left);
        Grid.SetColumn(centre, 1); g.Children.Add(centre);
        Grid.SetColumn(right, 2); g.Children.Add(right);
        return g;
    }

    // ── the backend, read as the JSON the page was given ────────────────────────────────────

    internal static JsonObject Call(object? result)
    {
        try { return JsonSerializer.SerializeToNode(result) as JsonObject ?? new JsonObject(); }
        catch { return new JsonObject(); }
    }

    internal static string Str(JsonObject o, string key) => o[key]?.ToString() ?? "";

    // ── a short message at the bottom of the window ─────────────────────────────────────────

    Border? _toast;
    DispatcherTimer? _toastTimer;

    internal void Toast(string text)
    {
        if (_toast is null)
        {
            _toast = new Border
            {
                Background = Brush.Parse("#2F2718"), BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 9), Margin = new Thickness(0, 0, 0, 46),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
                Child = new TextBlock { FontSize = 12 },
            };
            _layers.Children.Add(_toast);
        }
        ((TextBlock)_toast.Child!).Text = text;
        _toast.IsVisible = true;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) => { _toast.IsVisible = false; _toastTimer?.Stop(); };
        _toastTimer.Start();
    }

    // ── dialogs over the window ─────────────────────────────────────────────────────────────

    Control? _dialog;

    internal void ShowDialog(Control box)
    {
        CloseDialog();
        var ov = new Border { Child = box };
        ov.Classes.Add("overlay");
        box.HorizontalAlignment = HorizontalAlignment.Center;
        box.VerticalAlignment = VerticalAlignment.Center;
        _dialog = ov;
        _layers.Children.Add(ov);
    }

    internal void CloseDialog()
    {
        if (_dialog is not null) _layers.Children.Remove(_dialog);
        _dialog = null;
    }

    // ── Settings: the game folder and the asset import (the Python studio's Settings dialog) ──

    readonly TextBox _gamePath = Inp("…\\steamapps\\common\\Mini Ninjas", mono: true);
    readonly TextBlock _gameState = Hint("checking…");
    readonly Button _import = Sbtn("Import assets"), _cancel = Sbtn("Cancel"), _openAssets = Sbtn("Open folder");
    readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 100, Value = 0 };
    readonly TextBlock _importState = Hint("—");
    readonly TextBlock _assetsLine = Hint("");
    DispatcherTimer? _poll;
    Control? _settingsBox;

    void OpenSettings()
    {
        _settingsBox ??= BuildSettings();
        RefreshSettings();
        RefreshAssets();
        RefreshGameData();
        ShowDialog(_settingsBox);
    }

    Control BuildSettings()
    {
        _bar.Classes.Add("bar");
        _cancel.IsEnabled = false;
        var browse = Sbtn("Browse", false);
        var use = Sbtn("Use", false);
        browse.Click += async (_, _) => await Browse();
        use.Click += (_, _) =>
        {
            var r = Call(_api.set_game_path(_gamePath.Text));
            if (r["ok"]?.GetValue<bool>() != true) SetHint(_gameState, Str(r, "error"), "bad");
            else { RefreshSettings(); RefreshAssets(); EnsureGameData(); }
        };
        _import.Click += (_, _) => StartImport();
        _cancel.Click += (_, _) => _api.cancel_import();
        _openAssets.Click += (_, _) => _api.open_assets_folder();

        var pathRow = new DockPanel { Margin = new Thickness(0, 0, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(7, 0, 0, 0), Children = { browse, use } };
        DockPanel.SetDock(btns, Dock.Right);
        pathRow.Children.Add(btns);
        pathRow.Children.Add(_gamePath);

        var req = new TextBlock { Text = "REQUIRED", FontSize = 10, LetterSpacing = 0.6, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#D24B2C"), Margin = new Thickness(6, 0, 0, 0) };
        var close = new Button { Content = "Close" }; close.Classes.Add("sbtn");
        close.Click += (_, _) => { CloseDialog(); ModelsRefresh(); if (_mode == "audio") _ = ReadSoundsSafe(); };

        var box = new Border
        {
            Child = new ScrollViewer { MaxHeight = 640, Content = new StackPanel
            {
                Margin = new Thickness(0, 0, 12, 0),
                Children =
                {
                    new TextBlock { Text = "Settings", FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 18) },
                    UpdatesSection(),
                    new Border { Height = 18 },
                    new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7), Children = { Lab("Mini Ninjas game path", 0), req } },
                    pathRow,
                    WithTop(_gameState, 8),
                    WithTop(Hint("The studio reads the game's own files from here and never writes to it."), 6),

                    Lab("Game assets", 22),
                    Hint("Copies the game's level archives into the studio's own game assets folder. Models and the level editor read from that copy, so this runs once."),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(0, 10, 0, 0), Children = { _import, _cancel, _openAssets } },
                    _bar,
                    WithTop(_importState, 8),
                    WithTop(_assetsLine, 4),

                    GameDataSection(),

                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0), Children = { close } },
                },
            } },
        };
        box.Classes.Add("dialog");
        return box;
    }

    static Control WithTop(Control c, double top) { c.Margin = new Thickness(0, top, 0, 0); return c; }

    void RefreshSettings()
    {
        var s = Call(_api.settings());
        if (s["ok"]?.GetValue<bool>() != true) return;
        if (!_gamePath.IsFocused) _gamePath.Text = Str(s, "game_path");
        bool valid = s["game_valid"]?.GetValue<bool>() == true;
        if (Str(s, "game_path").Length == 0) SetHint(_gameState, "No game folder set yet.", "warn");
        else if (valid) SetHint(_gameState, "✓ ninja.exe found", "ok");
        else SetHint(_gameState, "ninja.exe is not in that folder", "bad");
        if (_poll is null) _import.IsEnabled = valid;
    }

    void RefreshAssets()
    {
        var a = Call(_api.assets());
        if (a["ok"]?.GetValue<bool>() != true) { SetHint(_assetsLine, "Could not read the assets folder.", "bad"); return; }
        int scenes = (a["scenes"] as JsonArray)?.Count ?? 0, archives = a["archives"]?.GetValue<int>() ?? 0, available = a["available"]?.GetValue<int>() ?? 0;
        if (scenes == 0) SetHint(_assetsLine, "Nothing imported yet" + (available > 0 ? $" — {available} archive(s) are available." : "."), "warn");
        else SetHint(_assetsLine, $"{archives} archive(s) in {scenes} scene(s) imported"
                                  + (available > 0 && archives < available ? $" · {available - archives} not imported yet" : ""), "ok");
    }

    void StartImport()
    {
        var r = Call(_api.import_assets());
        if (r["ok"]?.GetValue<bool>() != true) { SetHint(_importState, Str(r, "error") is { Length: > 0 } e ? e : "could not start", "bad"); return; }
        _import.IsEnabled = false; _cancel.IsEnabled = true;
        SetHint(_importState, "starting…", "");
        _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _poll.Tick += (_, _) => PollImport();
        _poll.Start();
    }

    void PollImport()
    {
        var p = Call(_api.import_progress());
        int done = p["done"]?.GetValue<int>() ?? 0, total = p["total"]?.GetValue<int>() ?? 0;
        _bar.Value = total > 0 ? Math.Round(done * 100.0 / total) : 0;
        if (p["finished"]?.GetValue<bool>() != true) { SetHint(_importState, $"{done} / {total} · {Str(p, "current")}", ""); return; }
        _poll?.Stop(); _poll = null;
        _import.IsEnabled = true; _cancel.IsEnabled = false;
        var err = Str(p, "error");
        if (err.Length > 0) SetHint(_importState, err, "bad");
        else SetHint(_importState, $"✓ {done} archive(s) · {Str(p, "current")}", "ok");
        RefreshAssets();
        RefreshSettings();
    }

    async Task Browse()
    {
        try
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Where is Mini Ninjas installed?", AllowMultiple = false });
            var path = picked.FirstOrDefault()?.TryGetLocalPath();
            if (path is null) return;
            var r = Call(_api.set_game_path(path));
            if (r["ok"]?.GetValue<bool>() != true) SetHint(_gameState, Str(r, "error"), "bad");
        }
        catch (Exception e) { SetHint(_gameState, e.Message, "bad"); }
        RefreshSettings();
        RefreshAssets();
    }

    /// <summary>The backend's own folder picker; this window picks folders itself (<see cref="Browse"/>).</summary>
    public string? PickFolder(string title) => null;

    // ── the title bar ───────────────────────────────────────────────────────────────────────

    /// <remarks>⚠ The caption is Windows': dark mode on, backdrop off, the studio's ground and ink.</remarks>
    void DarkTitleBar()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (TryGetPlatformHandle() is not { } h || h.Handle == IntPtr.Zero) return;
            void Set(int attr, int value) { DwmSetWindowAttribute(h.Handle, attr, ref value, sizeof(int)); }
            Set(20, 1);
            Set(38, 1);
            Set(35, (0x0d << 16) | (0x12 << 8) | 0x15);   // caption #15120d, COLORREF = 0x00BBGGRR
            Set(36, (0xd5 << 16) | (0xe4 << 8) | 0xec);   // caption text #ece4d5
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
