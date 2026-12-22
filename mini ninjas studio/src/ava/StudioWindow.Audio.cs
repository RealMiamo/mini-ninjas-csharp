using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The AUDIO tab: every sound in the game's files (<see cref="GameSounds"/>), by the game's own folders. Picking one plays
/// it; one or many can be written as .wav.
/// </summary>
/// <remarks>
/// (the author 2026-12-20: "in mod studio C# can you add a audio section with all the sounds from the file".)
/// </remarks>
public partial class StudioWindow
{
    /// <summary>A folder of the game's, and how many sounds are in it and the ones below it. "" is all of them.</summary>
    sealed class SoundFolder(string path, string label, int depth, int count, bool more)
    {
        public string Path => path;
        public string Label => label;
        public int Depth => depth;
        public int Count => count;
        public bool More => more;                       // (there are folders in it)
        public bool Open;
        public TextBlock? Mark;
    }

    Control? _soundView;
    readonly SoundPlayer _player = new();
    readonly WaveView _sWave = new() { Height = 92 };
    readonly AvaloniaList<SoundFolder> _sTree = [];
    readonly ListBox _sFolders = new(), _sList = new();
    readonly TextBox _sSearch = Inp("Search sounds…");
    readonly ComboBox _sLanguage = new() { FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly TextBlock _sState = Hint("Reading the game's sounds…"), _sEmpty = Hint("");
    readonly TextBlock _sName = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _sTime = new() { FontSize = 12, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center };
    readonly Button _sPlay = new() { Content = "Play", Width = 78, HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = false };
    readonly CheckBox _sLoop = new() { Content = "loop", FontSize = 11.5, MinHeight = 0 }, _sAuto = new() { Content = "play when picked", FontSize = 11.5, MinHeight = 0 };
    readonly Slider _sVolume = new() { Minimum = 0, Maximum = 1, Width = 120, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _sDetails = new() { Margin = new Thickness(16) };
    readonly DispatcherTimer _sTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    List<GameSound>? _sounds;
    string? _soundsOf;                                  // the game folder they are from
    int _soundLevels;
    List<GameSound> _sShown = [];
    GameSound? _sNow;                                   // in the player
    int _sTicket;
    bool _sFilling, _sFolding, _sResume, _sScrubbing;

    string SoundLanguage => _sLanguage.SelectedIndex is > 0 and var i ? GameSounds.Languages[i].Key : "";
    static string PathText(string folder) => folder.Replace("/", " / ");
    static bool IsMenu(string level) => level.Equals("frontend", StringComparison.OrdinalIgnoreCase);
    static string Words(GameSound s) => s.Title.Replace('_', ' ');
    /// <summary>0:07.3, and whole seconds from a minute on.</summary>
    static string Clock(double s) => s < 60 ? "0:" + (Math.Floor(s * 10) / 10).ToString("00.0", CultureInfo.InvariantCulture) : TimeSpan.FromSeconds(Math.Floor(s)) is var t && t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    static string Size(long b) => b >= 1_000_000_000 ? $"{(b / 1e9).ToString("0.0", CultureInfo.InvariantCulture)} GB" : b >= 1_000_000 ? $"{(b / 1e6).ToString("0.0", CultureInfo.InvariantCulture)} MB" : $"{Math.Max(1, b / 1000)} KB";
    static string Long(double s) => s >= 3600 ? $"{(int)(s / 3600)} h {(int)(s / 60) % 60} min" : s >= 60 ? $"{(int)(s / 60)} min {(int)s % 60} s" : $"{s.ToString("0.0", CultureInfo.InvariantCulture)} s";

    // ── the tab ──────────────────────────────────────────────────────────────────────────

    Control BuildAudio()
    {
        // left: the game's folders, and the language of what is spoken
        _sFolders.ItemsSource = _sTree;
        _sFolders.ItemTemplate = new FuncDataTemplate<SoundFolder>((f, _) => f is null ? null : FolderControl(f), supportsRecycling: false);
        ScrollViewer.SetHorizontalScrollBarVisibility(_sFolders, ScrollBarVisibility.Disabled);
        _sFolders.SelectionChanged += (_, e) =>
        {
            if (e.AddedItems.Count == 0 || e.AddedItems[0] is not SoundFolder f) return;
            FillSounds();
            if (!f.Open && !_sFolding) Dispatcher.UIThread.Post(() => Unfold(f, true));          // (not while the list is in the middle of telling us)
        };
        _sFolders.KeyDown += (_, e) =>
        {
            if (_sFolders.SelectedItem is not SoundFolder f || e.Key is not (Key.Left or Key.Right)) return;
            Unfold(f, e.Key == Key.Right);
            e.Handled = true;
        };
        _sLanguage.Classes.Add("inp");
        _sLanguage.ItemsSource = GameSounds.Languages.Select(l => l.Label).ToList();
        _sLanguage.SelectedIndex = Math.Max(0, Array.FindIndex(GameSounds.Languages, l => l.Key == Api.Setting("sound_language")));
        _sLanguage.SelectionChanged += (_, _) =>
        {
            Api.SetSetting("sound_language", SoundLanguage);
            bool on = _player.Playing;
            FillSounds();
            if (_sNow is { By.Count: > 1 } s) _ = LoadSound(s, on);
        };
        var foot = new StackPanel { Children = { Lab("Language", 14), _sLanguage, WithTop(Hint("The story is spoken in six languages. All other sounds are the same in every one."), 6) } };
        var head = Lab("Folders");
        DockPanel.SetDock(head, Dock.Top); DockPanel.SetDock(foot, Dock.Bottom);
        var left = new DockPanel { Margin = new Thickness(12), Children = { head, foot, _sFolders } };

        // the middle: search, the sounds, and the player under them
        _sList.SelectionMode = SelectionMode.Multiple;
        _sList.ItemTemplate = new FuncDataTemplate<GameSound>((s, _) => s is null ? null : SoundControl(s), supportsRecycling: false);
        ScrollViewer.SetHorizontalScrollBarVisibility(_sList, ScrollBarVisibility.Disabled);
        _sList.SelectionChanged += (_, _) => SoundPicked();
        _sList.DoubleTapped += (_, _) => { if (_sNow is not null && PickedSounds() is [var s] && s == _sNow) { _player.Seek(0); PlaySound(); } };
        _sList.ContextRequested += (_, e) =>
        {
            // ⚠ the list picks the row under a right click by itself (and keeps a selection it is part of)
            e.Handled = true;
            var items = PickedSounds();
            if (items.Count == 0 || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null) return;
            (_openMenu = SoundMenu(items)).Open(_sList);
        };
        _sSearch.TextChanged += (_, _) => FillSounds();
        _sState.VerticalAlignment = VerticalAlignment.Center; _sState.Margin = new Thickness(14, 0, 2, 0);
        DockPanel.SetDock(_sState, Dock.Right);
        var top = new DockPanel { Margin = new Thickness(12, 12, 12, 8), Children = { _sState, _sSearch } };
        _sEmpty.HorizontalAlignment = HorizontalAlignment.Center; _sEmpty.VerticalAlignment = VerticalAlignment.Center; _sEmpty.TextAlignment = TextAlignment.Center; _sEmpty.MaxWidth = 420;
        _sEmpty.IsHitTestVisible = false;
        _sList.Margin = new Thickness(8, 0, 8, 8);

        _sPlay.Classes.Add("primary");
        _sPlay.Click += (_, _) => TogglePlay();
        ToolTip.SetTip(_sPlay, "Space");
        _sLoop.IsCheckedChanged += (_, _) => _player.Loop = _sLoop.IsChecked == true;
        ToolTip.SetTip(_sLoop, "Over and over, the way the game plays most of its music and ambience");
        _sAuto.IsChecked = Api.Setting("sound_auto") != "off";
        _sAuto.IsCheckedChanged += (_, _) => Api.SetSetting("sound_auto", _sAuto.IsChecked == true ? "on" : "off");
        ToolTip.SetTip(_sAuto, "Play a sound as soon as it is picked in the list");
        double volume = double.TryParse(Api.Setting("sound_volume"), NumberStyles.Float, CultureInfo.InvariantCulture, out var was) ? Math.Clamp(was, 0, 1) : 0.7;
        _sVolume.Value = volume;
        _player.Volume = Program.Has("--mute") ? 0 : volume;                         // (a test: nothing is heard)
        _sVolume.ValueChanged += (_, e) => { if (!Program.Has("--mute")) _player.Volume = e.NewValue; };
        _sVolume.AddHandler(PointerReleasedEvent, (_, _) => KeepVolume(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        _sVolume.LostFocus += (_, _) => KeepVolume();
        void KeepVolume() => Api.SetSetting("sound_volume", _sVolume.Value.ToString("0.00", CultureInfo.InvariantCulture));
        _sWave.Wanted += (at, done) =>
        {
            if (!_player.Loaded) return;
            if (!_sScrubbing) { _sScrubbing = true; _sResume = _player.Playing; _player.Pause(); }
            _player.Seek(at * _player.Length);
            if (done) { _sScrubbing = false; if (_sResume && at < 1) _player.Play(); }
            ShowPlace();
        };
        _sTimer.Tick += (_, _) => ShowPlace();
        DockPanel.SetDock(_sName, Dock.Left);
        ToolTip.SetTip(_sOrig, "This sound has a new one in your mod: hear the game's own instead");
        _sOrig.IsCheckedChanged += (_, _) => { if (_sNow is { } s) _ = LoadSound(s, _player.Playing); };
        var volumeLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new TextBlock { Text = "Volume", FontSize = 11.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center }, _sVolume } };
        DockPanel.SetDock(volumeLine, Dock.Right);
        DockPanel.SetDock(_sTime, Dock.Right); _sTime.Margin = new Thickness(12, 0, 0, 0);
        var player = new Border
        {
            Background = Brush.Parse("#1C1811"), BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 12),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new DockPanel { Children = { _sTime, _sName, _sNewName } },
                    _sWave,
                    new DockPanel { Children = { volumeLine, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { _sPlay, _sLoop, _sAuto, _sOrig } } } },
                },
            },
        };
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(player, Dock.Bottom);
        var centre = new DockPanel { Background = Brush.Parse("#15120D"), Children = { top, player, new Panel { Children = { _sList, _sEmpty } } } };

        // Space plays and pauses, unless what has the focus uses it itself. (Down and up: a button clicks on the way up.)
        void Space(object? _, KeyEventArgs e)
        {
            if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None) return;
            for (var v = e.Source as Visual; v is not null && v != centre; v = v.GetVisualParent())
                if (v is TextBox or ComboBox or Slider || v is Button && v != _sPlay) return;
            e.Handled = true;
            if (e.RoutedEvent == KeyDownEvent) TogglePlay();
        }
        centre.AddHandler(KeyDownEvent, Space, RoutingStrategies.Tunnel);
        centre.AddHandler(KeyUpEvent, Space, RoutingStrategies.Tunnel);
        Closed += (_, _) => _player.Dispose();     // (not Closing: a close can still be called off -- unsaved work)

        BuildSoundExport();
        ShowSound(null);
        ShowSoundDetails();
        var right = new Border
        {
            BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent, CornerRadius = new CornerRadius(6),
            Child = new ScrollViewer { Content = _sDetails, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        };
        WireSoundDrops(player, right);
        return Columns(Side(left, true), centre, Side(right, false));
    }

    void AudioActivated()
    {
        ProjectActions();
        AudioHeader();
        Status(viewer: "ready", selected: _sNow is { } s ? Words(s) : "—", right: "");
        _sTimer.Start();
        _ = ReadSoundsSafe();
        // test hooks, for a look at it: --audio-folder "Music/MenuMusic", --audio-pick "name part" [--audio-at 0.4], --audio-search text
        if (Program.Arg("--audio-pick") is { } want) Dispatcher.UIThread.Post(async () =>
        {
            for (int w = 0; w < 200 && _sounds is null; w++) await Task.Delay(50);
            foreach (var part in (Program.Arg("--audio-folder") ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries))
            { if (_sTree.FirstOrDefault(f => f.Path.EndsWith(part)) is { } f) _sFolders.SelectedItem = f; await Task.Delay(100); }
            _sSearch.Text = Program.Arg("--audio-search") ?? ""; await Task.Delay(100);
            foreach (var p in want.Split(';')) if (_sShown.FindIndex(s => s.Name.Contains(p)) is >= 0 and var i) { _sList.Selection.Select(i); _sList.ScrollIntoView(i); await Task.Delay(700); }
            if (double.TryParse(Program.Arg("--audio-at"), NumberStyles.Float, CultureInfo.InvariantCulture, out var at)) { _player.Pause(); _player.Seek(at * _player.Length); }
        });
    }

    /// <summary>Another tab is opened: nothing plays on where there is no button to stop it.</summary>
    void AudioLeft() { _player.Pause(); _sTimer.Stop(); ShowPlace(); }

    async Task ReadSoundsSafe()
    {
        try
        {
            var game = _api.CleanGame();
            if (game == "" || !Directory.Exists(game)) { _sState.Text = ""; _sEmpty.Text = "Choose the game folder in Settings first."; return; }
            if (_sounds is not null && _soundsOf == game && _sTree.Count > 0) { SoundTotals(); return; }
            _sEmpty.Text = "Reading the game's sounds…"; _sState.Text = "";
            var problems = await EnsureSoundData();
            foreach (var p in problems.Take(20)) App.Log("sounds", new Exception(p));
            if (_sounds is not { } all || _sTree.Count > 0) return;
            _sTree.Add(new("", "All sounds", 0, all.Count, false) { Open = true });
            foreach (var f in FoldersIn("", 0)) _sTree.Add(f);
            ReplacedFolder();
            _sFolders.SelectedIndex = 0;                // (fills the list)
            SoundTotals();
            if (problems.Count > 0) Toast($"{problems.Count} of the game's sound files could not be read: {problems[0]}");
        }
        catch (Exception e) { _sEmpty.Text = "The game's sounds could not be read: " + e.Message; App.Log("ReadSounds", e); }
    }

    void SoundTotals() { if (_mode == "audio" && _sounds is { } all) Status(right: $"{all.Count:N0} sounds · {Long(all.Sum(s => s.Data("").Seconds))}"); }

    // ── the folders ─────────────────────────────────────────────────────────────────────────

    /// <summary>The folders right below this one, the game's three big ones in a better order than the alphabet's.</summary>
    List<SoundFolder> FoldersIn(string path, int depth)
    {
        var under = path == "" ? "" : path + "/";
        var found = new Dictionary<string, (int Count, bool More)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _sounds!)
        {
            if (!s.Folder.StartsWith(under, StringComparison.OrdinalIgnoreCase) || s.Folder.Length == 0) continue;
            int end = s.Folder.IndexOf('/', under.Length);
            var name = s.Folder[under.Length..(end < 0 ? s.Folder.Length : end)];
            var (n, more) = found.GetValueOrDefault(name);
            found[name] = (n + 1, more || end >= 0);
        }
        static int Place(string n) => n switch { "Music" => 0, "Dialog" => 1, "SFX" => 2, _ => 3 };
        return [.. found.OrderBy(f => depth == 0 ? Place(f.Key) : 0).ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Select(f => new SoundFolder(under + f.Key, depth > 0 ? f.Key.Replace('_', ' ') : f.Key == "SFX" ? "Sound effects" : f.Key, depth, f.Value.Count, f.Value.More))];
    }

    void Unfold(SoundFolder f, bool open)
    {
        int at = _sTree.IndexOf(f);
        if (at < 0 || f.Open == open || !f.More) return;
        f.Open = open;
        if (f.Mark is { } m) m.Text = open ? "▾" : "▸";
        if (open) { _sTree.InsertRange(at + 1, FoldersIn(f.Path, f.Depth + 1)); return; }
        int n = 0;
        while (at + 1 + n < _sTree.Count && _sTree[at + 1 + n].Depth > f.Depth) n++;
        bool inside = _sFolders.SelectedIndex > at && _sFolders.SelectedIndex <= at + n;
        _sFolding = true;                               // (picking it is not a wish to open it again)
        if (inside) _sFolders.SelectedIndex = at;
        _sFolding = false;
        _sTree.RemoveRange(at + 1, n);
    }

    Control FolderControl(SoundFolder f)
    {
        var count = new TextBlock { Text = f.Count.ToString("N0"), FontSize = 10.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(count, Dock.Right);
        f.Mark = new TextBlock { Text = !f.More ? "" : f.Open ? "▾" : "▸", FontSize = 11, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center };
        var fold = new Border { Width = 16, Background = Brushes.Transparent, Child = f.Mark, IsVisible = f.Path != "" };
        if (f.More) fold.PointerPressed += (_, e) => { if (e.GetCurrentPoint(fold).Properties.IsLeftButtonPressed) { e.Handled = true; Unfold(f, !f.Open); } };
        DockPanel.SetDock(fold, Dock.Left);
        var label = new TextBlock { Text = f.Label, FontSize = 12, FontWeight = f.Depth == 0 ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
        if (f.Path == NewFolder) label.Foreground = NewGreen;   // ⚠ only set it here: a null Foreground draws NO text
        return new DockPanel
        {
            Margin = new Thickness(f.Depth * 13, 0, 0, 0), Background = Brushes.Transparent,
            Children = { count, fold, label },
        };
    }

    // ── the list ────────────────────────────────────────────────────────────────────────────

    /// <summary>The sounds of the folder that have every searched word in their name or folder; what was picked stays picked.</summary>
    void FillSounds()
    {
        if (_sounds is null) return;
        var folder = (_sFolders.SelectedItem as SoundFolder)?.Path ?? "";
        var words = (_sSearch.Text ?? "").Replace('_', ' ').Split([' ', '/'], StringSplitOptions.RemoveEmptyEntries);
        bool Fits(GameSound s) { if (words.Length == 0) return true; var n = s.Name.Replace('_', ' '); return words.All(w => n.Contains(w, StringComparison.OrdinalIgnoreCase)); }
        bool In(GameSound s) => folder == NewFolder ? _newSounds.ContainsKey(s.Name) : folder == "" || s.Name.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        var picked = PickedSounds().ToHashSet();
        _sShown = [.. _sounds.Where(s => In(s) && Fits(s))];
        _sFilling = true;
        try
        {
            _sList.ItemsSource = _sShown;
            int first = -1;
            for (int i = 0; i < _sShown.Count && picked.Count > 0; i++)
                if (picked.Contains(_sShown[i])) { _sList.Selection.Select(i); if (first < 0) first = i; }
            if (first > 0) _sList.ScrollIntoView(first);
            else if (_sShown.Count > 0) _sList.ScrollIntoView(0);
        }
        finally { _sFilling = false; }
        var lang = SoundLanguage;
        _sState.Text = $"{_sShown.Count:N0} {(_sShown.Count == 1 ? "sound" : "sounds")} · {Long(_sShown.Sum(s => NewOf(s)?.Pcm.Seconds ?? s.Data(lang).Seconds))}";
        int elsewhere = _sShown.Count > 0 || folder == "" ? 0 : _sounds.Count(Fits);
        _sEmpty.Text = _sShown.Count > 0 ? "" : folder == NewFolder && words.Length == 0 ? "Nothing is replaced. Drop a sound file on a sound to give it a new one." : elsewhere > 0 ? $"Nothing with that name in {folder[(folder.LastIndexOf('/') + 1)..]}. There {(elsewhere == 1 ? "is" : "are")} {elsewhere:N0} in All sounds." : "No sound has that name.";
        ShowSoundDetails();
    }

    /// <summary>The picked ones, in the list's order.</summary>
    List<GameSound> PickedSounds() => [.. _sList.Selection.SelectedIndexes.Order().Where(i => i >= 0 && i < _sShown.Count).Select(i => _sShown[i])];

    void SoundPicked()
    {
        if (_sFilling) return;
        _sGone = null;
        var l = PickedSounds();
        ShowSoundDetails();
        if (l is [var s] && s != _sNow) _ = LoadSound(s, _sAuto.IsChecked == true);
        else if (l is [_] && _sAuto.IsChecked == true && !_player.Playing) PlaySound();
    }

    // ── the player ──────────────────────────────────────────────────────────────────────────

    /// <summary>A sound into the player. A slower one that was picked before it is left out.</summary>
    async Task LoadSound(GameSound s, bool play)
    {
        int ticket = ++_sTicket;
        try
        {
            _player.Pause();
            var d = s.Data(SoundLanguage);
            var n = _sOrig.IsChecked == true ? null : NewOf(s);
            int channels = n?.Pcm.Channels ?? d.Channels, rate = n?.Pcm.Rate ?? d.Rate;
            var (pcm, peaks) = await Task.Run(() => { var p = n?.Pcm.Data ?? GameSounds.Decode(d); return (p, WaveView.Peaks.Of(p, channels)); });
            if (ticket != _sTicket) return;
            _player.Load(pcm, channels, rate);
            _sWave.Show(peaks);
            ShowSound(s);
            if (play && _mode == "audio") PlaySound();
        }
        catch (Exception e)
        {
            if (ticket != _sTicket) return;
            _player.Load([], 1, 44100); _sWave.Show(null); ShowSound(null);
            Toast($"{Words(s)} could not be read: {e.Message}"); App.Log("sound " + s.Name, e);
        }
    }

    void ShowSound(GameSound? s)
    {
        _sNow = s;
        _sName.Text = s is null ? "Pick a sound to hear it" : Words(s);
        _sName.Foreground = Brush.Parse(s is null ? "#9C8C74" : "#ECE4D5");
        var n = s is null ? null : NewOf(s);
        _sOrig.IsVisible = n is not null;
        _sNewName.Text = n?.File ?? "";
        _sNewName.IsVisible = n is not null && _sOrig.IsChecked != true;
        ToolTip.SetTip(_sNewName, n is null ? null : "Your mod's new sound for it");
        _sPlay.IsEnabled = s is not null;
        if (_mode == "audio") Status(selected: s is null ? "—" : Words(s));
        ShowPlace();
    }

    void PlaySound() { if (!_player.Loaded) return; _player.Play(); ShowPlace(); }

    void TogglePlay() { if (_player.Playing) _player.Pause(); else _player.Play(); ShowPlace(); }

    void ShowPlace()
    {
        if (_player.TakeProblem() is { } p) Toast(p);
        bool on = _player.Playing || _sScrubbing && _sResume;
        var text = on ? "Pause" : "Play";
        if (_sPlay.Content as string != text) _sPlay.Content = text;
        double at = _player.At, all = _player.Length;
        _sWave.At = all > 0 ? at / all : 0;
        var time = _player.Loaded ? $"{Clock(at)} / {Clock(all)}" : "";
        if (_sTime.Text != time) _sTime.Text = time;
        if (_mode == "audio" && _sExporting is null && _stViewer.Text is "ready" or "playing") Status(viewer: on ? "playing" : "ready");
    }

    // ── what it is ──────────────────────────────────────────────────────────────────────────

    void ShowSoundDetails()
    {
        _sDetails.Children.Clear();
        var l = PickedSounds();
        var lang = SoundLanguage;
        void Row(string k, string v)
        {
            var key = new TextBlock { Text = k, Width = 84, FontSize = 11.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(key, Dock.Left);
            _sDetails.Children.Add(new DockPanel { Margin = new Thickness(0, 2), Children = { key, new TextBlock { Text = v, FontSize = 11.5, TextWrapping = TextWrapping.Wrap } } });
        }
        void Head(string title, string under)
        {
            _sDetails.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, under == "" ? 10 : 0) });
            if (under != "") _sDetails.Children.Add(new TextBlock { Text = under, FontSize = 11, Foreground = Brush.Parse("#9C8C74"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 10) });
        }
        _sDetails.Children.Add(Lab("Sound"));
        if (l.Count == 0) _sDetails.Children.Add(Hint("Pick a sound in the list. Ctrl and Shift pick several."));
        else if (l is [var s])
        {
            var d = s.Data(lang);
            Head(Words(s), PathText(s.Folder));
            Row("Length", Long(d.Seconds));
            Row("Quality", $"{d.Rate:N0} Hz, {(d.Channels == 1 ? "mono" : d.Channels == 2 ? "stereo" : d.Channels + " channels")}");
            Row("In the game", Size(d.Bytes) + (d.Packed ? ", compressed" : ""));
            Row("As WAV", Size(d.WavBytes));
            if (s.By.Count > 1) Row("Spoken in", string.Join(", ", GameSounds.Languages.Where(x => s.By.ContainsKey(x.Key)).Select(x => x.Label)));
            Row("File", Path.GetFileName(d.File));
            // ⚠ a sound in no level's list is NEVER played (the game finds every sound through a level's list; cutscenes have
            // their sound in the film files)
            bool every = s.Levels.Count(l => !IsMenu(l)) == _soundLevels;
            if (s.Levels.Count > 0) Row("Levels", (every ? "Every level" : string.Join("\n", s.Levels.Where(l => !IsMenu(l)).Select(LevelLabel))) + (!s.Levels.Any(IsMenu) ? "" : s.Levels.Count == 1 ? "Main menu" : "\nMain menu"));
            else Row("Levels", "None: the game never plays this sound");
            if (NewOf(s) is { } n)
            {
                _sDetails.Children.Add(Lab("New sound in your mod", 18));
                _sDetails.Children.Add(new TextBlock { Text = n.File, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = NewGreen, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
                Row("Length", Long(n.Pcm.Seconds));
                Row("Plays as", $"{n.Pcm.Rate:N0} Hz, {Chan(n.Pcm.Channels)}");
                if (s.By.Count > 1) Row("Spoken in", "every language: the new one");
            }
        }
        else
        {
            Head($"{l.Count:N0} selected", "");
            Row("Length", Long(l.Sum(x => x.Data(lang).Seconds)));
            Row("As WAV", Size(l.Sum(x => x.Data(lang).WavBytes)));
            if (l.Count(x => NewOf(x) is not null) is > 0 and var nn) Row("New ones", $"{nn:N0} have a new sound in your mod");
        }
        if (l.Count > 0)
        {
            var go = Sbtn(l.Count == 1 ? "Export as WAV…" : $"Export {l.Count:N0} as WAV…");
            go.Click += async (_, _) => await ExportSoundsSafe(l);
            var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), Children = { go } };
            if (l is [var one])
            {
                var copy = Sbtn("Copy name");
                ToolTip.SetTip(copy, one.Name);
                copy.Click += async (_, _) => await CopySoundName(one);
                row.Children.Add(copy);
            }
            foreach (var b in row.Children) b.Margin = new Thickness(0, 0, 6, 0);
            _sDetails.Children.Add(row);
            // a new sound: from a file (or drop one on it), and the game's own back
            var swap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var played = l.Where(x => !Never(x)).ToList();
            if (played.Count > 0)
            {
                var pick = Sbtn(played.Count == 1 ? "Replace with…" : $"Replace {played.Count:N0} with…");
                ToolTip.SetTip(pick, "A sound file of your own (.wav, .mp3, .flac…) for it, in your mod. Or drop one on it in the list.");
                pick.Click += async (_, _) => await ReplaceWithPicker(played);
                swap.Children.Add(pick);
            }
            var replaced = l.Where(x => NewOf(x) is not null).ToList();
            if (replaced.Count > 0)
            {
                var back = Sbtn(replaced.Count == 1 ? "Put the original back" : $"Put {replaced.Count:N0} originals back");
                back.Click += (_, _) => PutBack(replaced);
                swap.Children.Add(back);
            }
            foreach (var b in swap.Children) b.Margin = new Thickness(0, 0, 6, 0);
            if (swap.Children.Count > 0) _sDetails.Children.Add(swap);
        }
        if (_sShown.Count > 1)
        {
            _sDetails.Children.Add(Lab("Everything in the list", 22));
            var all = Sbtn($"Export all {_sShown.Count:N0} as WAV…");
            all.HorizontalAlignment = HorizontalAlignment.Left;
            all.Click += async (_, _) => await ExportSoundsSafe([.. _sShown]);
            _sDetails.Children.Add(all);
            _sDetails.Children.Add(WithTop(Hint($"{Size(_sShown.Sum(x => x.Data(lang).WavBytes))}{(OneFolder(_sShown) ? "." : ", sorted into the same folders as here.")}"), 8));
        }
        _sDetails.Children.Add(_sExpBox);
        _sDetails.Children.Add(WithTop(Hint("Drop a sound file (.wav, .mp3, .flac…) on a sound in the list, and your mod has it instead. Mod Builder exports it."), 22));
        _sDetails.Children.Add(WithTop(Hint("The game's films have their own sound inside the film files. Those are not in this list."), 10));
        SoundExportBox();
    }

    async Task CopySoundName(GameSound s)
    {
        try { if (Clipboard is { } c) { await c.SetTextAsync(s.Name); Toast("Copied: " + s.Name); } }
        catch (Exception e) { Toast("could not copy: " + e.Message); }
    }

    ContextMenu SoundMenu(List<GameSound> l)
    {
        var menu = new ContextMenu();
        var go = new MenuItem { Header = l.Count == 1 ? "Export as WAV…" : $"Export {l.Count:N0} as WAV…" };
        go.Click += async (_, _) => await ExportSoundsSafe(l);
        menu.Items.Add(go);
        if (l is [var s])
        {
            var copy = new MenuItem { Header = "Copy name" };
            copy.Click += async (_, _) => await CopySoundName(s);
            menu.Items.Add(copy);
        }
        var played = l.Where(x => !Never(x)).ToList();
        var replaced = l.Where(x => NewOf(x) is not null).ToList();
        if (played.Count > 0 || replaced.Count > 0) menu.Items.Add(new Separator());
        if (played.Count > 0)
        {
            var pick = new MenuItem { Header = played.Count == 1 ? "Replace with…" : $"Replace {played.Count:N0} with…" };
            pick.Click += async (_, _) => await ReplaceWithPicker(played);
            menu.Items.Add(pick);
        }
        if (replaced.Count > 0)
        {
            var back = new MenuItem { Header = replaced.Count == 1 ? "Put the original back" : $"Put {replaced.Count:N0} originals back" };
            back.Click += (_, _) => PutBack(replaced);
            menu.Items.Add(back);
        }
        return menu;
    }

    // ── to .wav ─────────────────────────────────────────────────────────────────────────────

    readonly TextBlock _sExpText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar _sExpBar = new() { Minimum = 0, Maximum = 1 };
    readonly Button _sExpStop = Sbtn("Stop"), _sExpOpen = Sbtn("Open folder");
    readonly Border _sExpBox = new()
    {
        IsVisible = false, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(11, 9), CornerRadius = new CornerRadius(8),
        Background = Brush.Parse("#272016"), BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(1),
    };
    CancellationTokenSource? _sExporting;
    string? _sGone;                                     // the folder the last export went to, until something else is picked

    void BuildSoundExport()
    {
        _sExpBar.Classes.Add("bar");
        _sExpStop.Click += (_, _) => _sExporting?.Cancel();
        _sExpOpen.Click += (_, _) =>
        {
            if (_sGone is not { } f || !Directory.Exists(f)) return;
            try { Process.Start(new ProcessStartInfo(f) { UseShellExecute = true }); } catch (Exception e) { Toast(e.Message); }
        };
        foreach (var b in new[] { _sExpStop, _sExpOpen }) b.HorizontalAlignment = HorizontalAlignment.Left;
        _sExpBox.Child = new StackPanel { Children = { _sExpText, _sExpBar, WithTop(_sExpStop, 8), WithTop(_sExpOpen, 8) } };
    }

    void SoundExportBox()
    {
        bool on = _sExporting is not null;
        _sExpBox.IsVisible = on || _sGone is not null;
        _sExpBar.IsVisible = _sExpStop.IsVisible = on;
        _sExpOpen.IsVisible = !on && _sGone is not null;
    }

    /// <summary>The file's name: the sound's, and the language where it is another than everybody's.</summary>
    static string WavName(GameSound s, string lang) =>
        FbxFile.SafeName(s.Title) + (lang != "" && s.By.ContainsKey(lang) ? $" ({GameSounds.Languages.First(l => l.Key == lang).Label})" : "") + ".wav";

    static bool OneFolder(List<GameSound> l) => l.All(s => s.Folder.Equals(l[0].Folder, StringComparison.OrdinalIgnoreCase));

    async Task ExportSoundsSafe(List<GameSound> l)
    {
        try
        {
            if (l.Count == 0) return;
            if (_sExporting is not null) { Toast("An export is already running."); return; }
            var lang = SoundLanguage;
            if (l is [var s])
            {
                var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Export as WAV", SuggestedFileName = WavName(s, lang), DefaultExtension = "wav",
                    FileTypeChoices = [new FilePickerFileType("WAV sound") { Patterns = ["*.wav"] }],
                });
                if (f?.TryGetLocalPath() is { } path) await ExportSounds(l, lang, Path.GetDirectoryName(path)!, path);
                return;
            }
            var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Folder for {l.Count:N0} WAV files ({Size(l.Sum(x => x.Data(lang).WavBytes))})", AllowMultiple = false });
            if (dirs.Count > 0 && dirs[0].TryGetLocalPath() is { } dir) await ExportSounds(l, lang, dir, null);
        }
        catch (Exception e) { Toast("could not export: " + e.Message); App.Log("ExportSounds", e); }
    }

    /// <summary>
    /// Write them, off the UI thread: one under the name that was chosen, several into the game's own folders below
    /// <paramref name="dir"/> (or right into it when they all lie in the same one). Several never write over a file.
    /// </summary>
    async Task<(int Done, List<string> Failed)> ExportSounds(List<GameSound> l, string lang, string dir, string? single)
    {
        var failed = new List<string>();
        long need = l.Sum(x => x.Data(lang).WavBytes);
        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(dir)) is { Length: > 0 } root && !root.StartsWith(@"\\") && new DriveInfo(root).AvailableFreeSpace is var free && free < need + 50_000_000)
            { Toast($"That needs {Size(need)}, and there is {Size(free)} free on {root}"); return (0, ["no room"]); }
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }        // (a drive that does not say: it will show)
        var stop = _sExporting = new CancellationTokenSource();
        _sGone = null;
        _sExpBar.Value = 0;
        _sExpText.Text = l.Count == 1 ? $"Exporting {Words(l[0])}…" : $"Exporting {l.Count:N0} sounds…";
        SoundExportBox();
        Status(viewer: "exporting…");
        bool flat = OneFolder(l);
        int done = 0;
        try
        {
            await Task.Run(() =>
            {
                var said = Stopwatch.StartNew(); int at = 0;
                foreach (var s in l)
                {
                    if (stop.IsCancellationRequested) return;
                    string? part = null;
                    try
                    {
                        var path = single;
                        if (path is null)
                        {
                            var into = flat ? dir : Path.Combine([dir, .. s.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(FbxFile.SafeName)]);
                            var name = WavName(s, lang);
                            path = Path.Combine(into, name);
                            for (int n = 2; File.Exists(path); n++) path = Path.Combine(into, $"{name[..^4]} {n}.wav");
                        }
                        part = path + ".part";                  // (a full disk leaves no half sound under its name)
                        GameSounds.WriteWav(part, s.Data(lang));
                        File.Move(part, path, overwrite: true);
                        done++;
                    }
                    catch (Exception e)
                    {
                        try { if (part is not null) File.Delete(part); } catch { }
                        failed.Add($"{Words(s)}: {e.Message}");
                        if (failed.Count <= 20) App.Log("export " + s.Name, e);
                        // a full disk, or a folder we may not write to: the rest would only fail the same way
                        if (e is UnauthorizedAccessException or IOException && failed.Count >= 3) return;
                    }
                    at++;
                    if (said.ElapsedMilliseconds < 120 && at < l.Count) continue;
                    said.Restart();
                    int now = at; var what = Words(s);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_sExporting != stop) return;
                        _sExpBar.Value = (double)now / l.Count;
                        if (l.Count > 1) _sExpText.Text = $"Exporting {now:N0} of {l.Count:N0} · {what}";
                    });
                }
            });
        }
        finally { _sExporting = null; Status(viewer: "ready"); }
        var line = done == 0 ? "Nothing was exported" : l.Count == 1 ? $"{Words(l[0])} exported" : $"{done:N0} sounds exported";
        if (stop.IsCancellationRequested) line += " · stopped";
        if (failed.Count > 0) line += $" · {failed.Count:N0} could not be: {failed[0]}" + (failed.Count > 1 ? "…" : "");
        _sGone = done > 0 ? dir : null;
        _sExpText.Text = line;
        SoundExportBox();
        Toast(line);
        return (done, failed);
    }

    /// <summary>
    /// <c>--audio-test &lt;folder&gt;</c>: the tab used the way a mouse and keyboard would, with the volume at 0 and without the
    /// file pickers; what happened goes to the error log. For checks with nobody at the PC.
    /// </summary>
    async Task AudioTest(string dir)
    {
        var log = new List<string>();
        int bad = 0;
        void Ok(bool ok, string what) { if (!ok) bad++; log.Add((ok ? "ok   " : "BAD  ") + what); }
        async Task Until(Func<bool> f, int ms = 5000) { for (var c = Stopwatch.StartNew(); !f() && c.ElapsedMilliseconds < ms;) await Task.Delay(10); }
        try
        {
            var clock = Stopwatch.StartNew();
            ShowMode("audio");
            _player.Volume = 0;
            await Until(() => _sounds is not null, 30000);
            Ok(_sounds is not null, $"read in {clock.ElapsedMilliseconds} ms: {_stRight.Text}; {_sState.Text}; folders {string.Join(", ", _sTree.Select(f => $"{f.Label} {f.Count}"))}");
            var auto = _sAuto.IsChecked; _sAuto.IsChecked = true;
            _sLanguage.SelectedIndex = 0;
            async Task Folder(string label) { _sFolders.SelectedIndex = _sTree.ToList().FindIndex(f => f.Label == label); await Task.Delay(60); }
            async Task Pick(GameSound s) { _sList.Selection.Clear(); _sList.Selection.Select(_sShown.IndexOf(s)); await Until(() => _sNow == s && _player.Playing, 3000); }

            // folders
            int before = _sTree.Count;
            await Folder("Music");
            Ok(_sTree.Count > before && _sShown.All(s => s.Folder.StartsWith("Music")), $"Music: {_sState.Text}, {_sTree.Count - before} folders under it");
            await Folder("MenuMusic");
            Ok(_sShown.Count == 2, $"MenuMusic: {string.Join(", ", _sShown.Select(Words))}");
            Unfold(_sTree[1], false); await Task.Delay(60);
            Ok(_sTree.Count == before && (_sFolders.SelectedItem as SoundFolder)?.Label == "Music", $"folded up: {_sTree.Count} rows, {(_sFolders.SelectedItem as SoundFolder)?.Label} picked");
            Ok(_sTree.Skip(1).Where(f => f.Depth == 0).Sum(f => f.Count) + _sounds!.Count(s => s.Folder == "") == _sounds!.Count, "the folders hold every sound");
            // search
            _sSearch.Text = "whoosh 001"; await Task.Delay(60);
            Ok(_sShown.Count == 0 && _sEmpty.Text!.Contains("All sounds"), $"search in Music: {_sEmpty.Text}");
            await Folder("All sounds");
            Ok(_sShown.Count > 0 && _sShown.All(s => s.Name.Contains("whoosh", StringComparison.OrdinalIgnoreCase)), $"search in all: {_sState.Text}: {string.Join(", ", _sShown.Take(5).Select(Words))}");
            _sSearch.Text = "zzz"; await Task.Delay(30); Ok(_sShown.Count == 0, _sEmpty.Text!);
            _sSearch.Text = ""; await Task.Delay(60); Ok(_sShown.Count == _sounds!.Count, "search emptied: " + _sState.Text);

            // playing: each kind, followed by the clock
            var kinds = _sounds!.Where(s => s.Data("").Seconds > 1.5).GroupBy(s => (s.Data("").Codec, s.Data("").Channels, Rate: s.Data("").Rate switch { < 8000 => 0, < 30000 => 1, _ => 2 }, s.Streamed)).Select(g => g.OrderBy(s => s.Data("").Rate).First());
            await Pick(_sounds!.First(s => s.Title.StartsWith("GraveyardMusic"))); await Until(() => _player.At > 0.3);          // (the first one wakes the sound output up)
            foreach (var s in kinds)
            {
                await Pick(s);
                double a = _player.At; var t = Stopwatch.StartNew(); await Task.Delay(700); double went = _player.At - a, gone = t.Elapsed.TotalSeconds;
                Ok(_player.Playing && Math.Abs(went - gone) < 0.15, $"plays {Words(s)} ({s.Data("").Rate} Hz, {s.Data("").Channels} ch, {(s.Data("").Packed ? "packed" : "plain")}{(s.Streamed ? ", streamed" : "")}): {went:0.00} s in {gone:0.00} s; {_stViewer.Text}, {_sPlay.Content}, {_sTime.Text}");
            }
            // space, and seeking
            var tune = _sounds!.First(s => s.Title.StartsWith("JapanMedley")); await Pick(tune);
            void Space(Control on) { foreach (var ev in new[] { KeyDownEvent, KeyUpEvent }) on.RaiseEvent(new KeyEventArgs { RoutedEvent = ev, Key = Key.Space, Source = on }); }
            _sList.ScrollIntoView(_sShown.IndexOf(tune)); await Task.Delay(200);
            Space(_sList.ContainerFromIndex(_sShown.IndexOf(tune))!); await Task.Delay(50);
            double stood = _player.At; await Task.Delay(200);
            Ok(!_player.Playing && _player.At == stood && PickedSounds().Count == 1, $"Space pauses at {stood:0.00}, still {PickedSounds().Count} picked");
            Space(_sPlay); await Task.Delay(50); Ok(_player.Playing, "Space on the button plays (once, not twice)");
            _sAuto.Focus(); Space(_sAuto); Ok(_player.Playing && _sAuto.IsChecked == false, $"Space on a check box is its own (playing {_player.Playing}, checked {_sAuto.IsChecked}, focused {_sAuto.IsFocused})"); _sAuto.IsChecked = true;
            _sWave.RaiseEvent(new PointerPressedEventArgs(_sWave, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), this, _sWave.TranslatePoint(new Point(_sWave.Bounds.Width / 2, 20), this)!.Value, 0, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
            bool held = !_player.Playing && _sPlay.Content as string == "Pause"; double half = _player.At;
            _sWave.RaiseEvent(new PointerReleasedEventArgs(_sWave, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), this, _sWave.TranslatePoint(new Point(_sWave.Bounds.Width * 0.75, 20), this)!.Value, 0, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
            await Task.Delay(300);
            Ok(held && Math.Abs(half / _player.Length - 0.5) < 0.01 && _player.Playing && Math.Abs(_player.At / _player.Length - 0.75) < 0.01, $"dragged from {half:0.0} to {_player.At:0.0} of {_player.Length:0.0}, plays on");
            // the end, loop, and again from the beginning
            var brief = _sounds!.Where(s => s.Data("").Seconds is > 0.4 and < 0.6).First(); await Pick(brief);
            await Until(() => !_player.Playing, 3000); await Task.Delay(50);
            Ok(!_player.Playing && Math.Abs(_player.At - _player.Length) < 0.002 && _sPlay.Content as string == "Play", $"{Words(brief)} ends at {_player.At:0.000} of {_player.Length:0.000}");
            TogglePlay(); await Task.Delay(150); Ok(_player.Playing && _player.At < _player.Length * 0.7, $"played again from the beginning: {_player.At:0.00}");
            _sLoop.IsChecked = true; double most = 0; int back = 0; double prev = 0;
            for (var c = Stopwatch.StartNew(); c.ElapsedMilliseconds < 2500;) { await Task.Delay(15); double x = _player.At; if (x < prev) back++; prev = x; most = Math.Max(most, x); }
            Ok(_player.Playing && back is >= 3 and <= 7 && most <= _player.Length, $"loops: {back} times round in 2.5 s, never past {most:0.000}");
            _sLoop.IsChecked = false; await Until(() => !_player.Playing, 2000); Ok(!_player.Playing, "loop off: it ends");
            // what this PC's output does not take, and a very short one
            using (var odd = new SoundPlayer { Volume = 0 })
            {
                foreach (var (ch, rate) in new[] { (6, 48000), (1, 400), (2, 700_000) })
                {
                    odd.Load(new short[ch * rate * 2], ch, rate); odd.Play(); await Task.Delay(600);
                    Ok(odd.Playing && odd.At is > 0.2 and < 0.75, $"{ch} channels at {rate} Hz: {odd.At:0.00} s, {odd.TakeProblem() ?? "no problem"}"); odd.Pause();
                }
                odd.Load([1, 2, 3], 1, 44100); odd.Play(); await Until(() => !odd.Playing); Ok(!odd.Playing && odd.TakeProblem() is null, "three samples long");
                odd.Load([], 1, 44100); odd.Play(); Ok(!odd.Playing, "nothing in it");
            }
            // picked faster than they load; threads and handles let go of
            var me = Process.GetCurrentProcess(); int threads = me.Threads.Count, handles = me.HandleCount;
            foreach (var i in Enumerable.Range(0, 120)) { _sList.Selection.Clear(); _sList.Selection.Select(i * 7); await Task.Delay(5); }
            var last = _sShown[119 * 7]; await Until(() => _sNow == last); await Task.Delay(1500); me.Refresh();
            Ok(_sNow == last && _sName.Text == Words(last), $"120 picked in a row: {_sName.Text} in the player; threads {threads} -> {me.Threads.Count}, handles {handles} -> {me.HandleCount}");
            // several, by mouse
            _player.Pause(); _sList.Selection.Clear(); _sList.ScrollIntoView(0); await Task.Delay(300);
            Click(_sList.ContainerFromIndex(1)!, false, KeyModifiers.None); await Until(() => _player.Playing); var one = _sNow;
            Click(_sList.ContainerFromIndex(4)!, false, KeyModifiers.Shift); await Task.Delay(100);
            Ok(PickedSounds().Count == 4 && _sNow == one, $"click, shift click: {PickedSounds().Count} picked; {string.Join(" | ", _sDetails.Children.OfType<WrapPanel>().SelectMany(w => w.Children.OfType<Button>()).Select(b => b.Content))}");
            Click(_sList.ContainerFromIndex(2)!, true, KeyModifiers.None); await Task.Delay(200);
            Ok(_openMenu is { IsOpen: true } && PickedSounds().Count == 4, $"right click: {(_openMenu?.Items[0] as MenuItem)?.Header}"); _openMenu?.Close();
            Click(_sList.ContainerFromIndex(6)!, true, KeyModifiers.None); await Task.Delay(200);
            Ok(PickedSounds().Count == 1, $"right click on another: {string.Join(" / ", _openMenu!.Items.OfType<MenuItem>().Select(m => m.Header))}"); _openMenu?.Close();
            // languages
            var spoken = _sounds!.First(s => s.By.Count == 6 && s.By.Values.Select(d => d.Frames).Distinct().Count() == 6);
            await Pick(spoken);
            foreach (var i in Enumerable.Range(0, 6))
            {
                _sLanguage.SelectedIndex = i; await Task.Delay(400);
                Ok(_sNow == spoken && PickedSounds() is [var p] && p == spoken && Math.Abs(_player.Length - spoken.By[SoundLanguage].Seconds) < 0.01 && _player.Playing, $"{Words(spoken)} in {_sLanguage.SelectedItem}: {_player.Length:0.00} s, plays");
            }
            // another tab: quiet
            ShowMode("model"); await Task.Delay(200); Ok(!_player.Playing, "another tab: it pauses");
            ShowMode("audio"); await Task.Delay(200); Ok(!_player.Playing && _sShown.Count == _sounds!.Count && _sNow == spoken, "back: as it was, and quiet");

            // export: one, some of one folder, some of several, and the same again
            if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) { Ok(false, "the test's folder is not empty"); return; }
            _sLanguage.SelectedIndex = 1;
            bool Same(string path, GameSound s, string lang) { var b = File.ReadAllBytes(path); var pcm = GameSounds.Decode(s.Data(lang)); return b.Length == 44 + pcm.Length * 2 && MemoryMarshal.Cast<byte, short>(b.AsSpan(44)).SequenceEqual(pcm); }
            var f1 = System.IO.Path.Combine(dir, WavName(spoken, "ger")); var r = await ExportSounds([spoken], "ger", dir, f1);
            Ok(r.Done == 1 && Same(f1, spoken, "ger") && !Same(f1, spoken, ""), $"one: {System.IO.Path.GetFileName(f1)}; {_sExpText.Text}; open folder {_sExpOpen.IsVisible}");
            _sLanguage.SelectedIndex = 0;
            var menu = _sounds!.Where(s => s.Folder == "Music/MenuMusic").ToList(); var d2 = System.IO.Path.Combine(dir, "flat"); Directory.CreateDirectory(d2);
            r = await ExportSounds(menu, "", d2, null); Ok(r.Done == 2 && Directory.GetFiles(d2).Length == 2 && menu.All(s => Same(System.IO.Path.Combine(d2, FbxFile.SafeName(s.Title) + ".wav"), s, "")), $"one folder: {string.Join(", ", Directory.GetFiles(d2).Select(System.IO.Path.GetFileName))}");
            r = await ExportSounds(menu, "", d2, null); Ok(Directory.GetFiles(d2).Length == 4, "again: " + string.Join(", ", Directory.GetFiles(d2).Select(System.IO.Path.GetFileName)));
            var some = _sounds!.Where(s => s.Data("").Seconds < 3).Where((_, i) => i % 5 == 0).ToList(); var d3 = System.IO.Path.Combine(dir, "folders"); Directory.CreateDirectory(d3);
            clock.Restart(); r = await ExportSounds(some, "", d3, null);
            Ok(r.Done == some.Count && some.All(s => Same(System.IO.Path.Combine([d3, .. s.Folder.Split('/'), FbxFile.SafeName(s.Title) + ".wav"]), s, "")) && !Directory.EnumerateFiles(d3, "*.part", SearchOption.AllDirectories).Any(), $"{r.Done} of {some.Count} into their folders in {clock.ElapsedMilliseconds} ms; failed [{string.Join("; ", r.Failed.Take(3))}]");
            Ok(_sounds!.Select(s => string.Join('/', s.Folder.Split('/').Select(FbxFile.SafeName)) + "/" + WavName(s, "")).Distinct(StringComparer.OrdinalIgnoreCase).Count() == _sounds!.Count, "every sound has a file name of its own");
            var going = ExportSounds(_sounds!, "", System.IO.Path.Combine(dir, "stopped"), null); await Task.Delay(150); Ok(_sExpStop.IsVisible && _stViewer.Text == "exporting…", $"all: {_sExpText.Text}"); _sExporting?.Cancel(); r = await going;
            Ok(r.Done < _sounds!.Count && _sExpText.Text!.Contains("stopped"), _sExpText.Text!);
            _sAuto.IsChecked = auto; _player.Pause();
        }
        catch (Exception e) { bad++; log.Add("FAILED " + e); }
        finally { App.Log("audio test", new Exception($"{log.Count - bad} ok, {bad} bad" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", log))); }
    }
}
