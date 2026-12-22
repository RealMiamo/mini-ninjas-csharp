using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// NEW SOUNDS: a sound file dropped on one of the game's sounds in the Audio tab replaces it in the mod being made (Mod Builder
/// exports it; the launcher puts it into its copy of the game, see MiniNinjas.Mods.SoundSwap).
/// </summary>
/// <remarks>
/// (the author 2026-12-20: "on audio can you add hover audio file over an existing one too replace it for a mod", and "i want the
/// original file name too display still and the custom filename too display on the right of it maybe green text".)
/// <para>The row keeps the game's name; the new file's name is right after it, in green, and the length is the new one's. While
/// a file is held over a row, the row lights up and shows the name it would get. A new sound is made as the game wants it here,
/// once: 16 bits, the channels of the sound it replaces (one that is placed in the world is mono), at most 44.1 kHz. What the
/// project keeps is the file itself (or, when that is much bigger, the .wav made of it), so that it can be made again.</para>
/// <para>⚠ 475 of the game's sounds are in no level's list: the game never plays them (cutscene voices, some music; the films
/// have their own sound). A new one for those would change nothing, so it is refused, and said.</para>
/// </remarks>
public partial class StudioWindow
{
    /// <summary>A new sound for one of the game's.</summary>
    sealed class NewSound(string file, Pcm pcm, byte[] kept, string keptAs)
    {
        /// <summary>The name of the file it was made from, as shown.</summary>
        public string File => file;
        /// <summary>As it goes into the mod.</summary>
        public Pcm Pcm => pcm;
        /// <summary>What the project keeps to make it again, and the name those bytes are read as (their kind).</summary>
        public byte[] Kept => kept;
        public string KeptAs => keptAs;
    }

    /// <summary>A row of the list, for what changes on it.</summary>
    sealed record SoundRow(Border Box, TextBlock News, TextBlock Time);

    const string NewFolder = "\u0001new";
    const int LongestSound = 15 * 60;
    static readonly IBrush NewGreen = Brush.Parse("#7FDB94"), Quiet = Brush.Parse("#9C8C74"), Amber = Brush.Parse("#D69A34");

    readonly Dictionary<string, NewSound> _newSounds = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<GameSound, SoundRow> _sRows = [];
    readonly TextBlock _sNewName = new() { FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = NewGreen, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0, 0, 0), IsVisible = false };
    readonly CheckBox _sOrig = new() { Content = "play the game's own", FontSize = 11.5, MinHeight = 0, IsVisible = false };
    Border? _sPlayerBox;
    Control? _sDetailsBox;
    GameSound? _sDropOn;                                // the row a file is held over
    string _sDropName = "";
    Task<List<string>>? _soundsReading;

    NewSound? NewOf(GameSound s) => _newSounds.GetValueOrDefault(s.Name);
    static bool Never(GameSound s) => s.Levels.Count == 0;
    static string Chan(int n) => n == 1 ? "mono" : n == 2 ? "stereo" : n + " channels";

    // ── the game's sounds, read once (the tab, and a project that has new sounds) ────────────────────

    /// <summary>The game's sounds are read (once a game folder); what could not be read is returned.</summary>
    Task<List<string>> EnsureSoundData()
    {
        var game = _api.CleanGame();
        if (_sounds is not null && _soundsOf == game) return Task.FromResult(new List<string>());
        if (_soundsReading is { IsCompleted: false } going) return going;
        return _soundsReading = Read();
        async Task<List<string>> Read()
        {
            var problems = new List<string>();
            if (game == "" || !Directory.Exists(game)) return problems;
            var levels = ModelLevels();
            var all = await Task.Run(() => GameSounds.Read(game, levels, problems.Add));
            (_sounds, _soundsOf, _soundLevels) = (all, game, all.SelectMany(s => s.Levels).Distinct().Count(l => !IsMenu(l)));
            _sTree.Clear();
            _sRows.Clear();
            return problems;
        }
    }

    // ── a row ───────────────────────────────────────────────────────────────────────────────

    Control SoundControl(GameSound s)
    {
        var time = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) };
        DockPanel.SetDock(time, Dock.Right);
        var name = new TextBlock { Text = Words(s), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        DockPanel.SetDock(name, Dock.Left);
        var news = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 0, 0, 0) };
        var box = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 2), Margin = new Thickness(-7, -3),
            Child = new DockPanel
            {
                Children =
                {
                    time,
                    new StackPanel { Children =
                    {
                        new DockPanel { Children = { name, news } },
                        new TextBlock { Text = PathText(s.Folder), FontSize = 10, Foreground = Quiet, TextTrimming = TextTrimming.CharacterEllipsis },
                    } },
                },
            },
        };
        _sRows[s] = new SoundRow(box, news, time);
        ShowRow(s);
        return box;
    }

    void ShowRow(GameSound s)
    {
        if (!_sRows.TryGetValue(s, out var r)) return;
        var n = NewOf(s);
        bool over = _sDropOn == s, never = Never(s);
        r.News.Text = over ? (never ? "the game never plays this one" : "↓ " + _sDropName) : n?.File ?? "";
        r.News.Foreground = over && never ? Amber : NewGreen;
        r.News.IsVisible = r.News.Text.Length > 0;
        ToolTip.SetTip(r.News, n is null || over ? null : $"In this mod the game plays {n.File} here. Right click: Put the original back.");
        r.Time.Text = Clock(n?.Pcm.Seconds ?? s.Data(SoundLanguage).Seconds);
        r.Time.Foreground = n is null ? Quiet : NewGreen;
        r.Box.Background = !over ? Brushes.Transparent : Brush.Parse(never ? "#2A2116" : "#1B3324");
        r.Box.BorderBrush = !over ? Brushes.Transparent : never ? Amber : Brush.Parse("#4FA085");
    }

    // ── dropping files ────────────────────────────────────────────────────────────────────────

    /// <summary>The list, the player and the details take sound files from Explorer.</summary>
    void WireSoundDrops(Border player, Control details)
    {
        _sPlayerBox = player; _sDetailsBox = details;
        foreach (var c in new Control[] { _sList, player, details }) DragDrop.SetAllowDrop(c, true);
        _sList.AddHandler(DragDrop.DragOverEvent, (_, e) => Held(e, RowSound(e.Source) is { } s ? [s] : [], _sList));
        player.AddHandler(DragDrop.DragOverEvent, (_, e) => Held(e, _sNow is { } s ? [s] : [], player));
        details.AddHandler(DragDrop.DragOverEvent, (_, e) => Held(e, PickedSounds(), details));
        foreach (var c in new Control[] { _sList, player, details })
        {
            c.AddHandler(DragDrop.DragLeaveEvent, (_, _) => HoldOver(null, null));
            c.AddHandler(DragDrop.DropEvent, async (_, e) =>
            {
                var paths = DragPaths(e);
                List<GameSound> on = c == _sList ? (RowSound(e.Source) is { } s ? [s] : []) : c == player ? (_sNow is { } n ? [n] : []) : PickedSounds();
                HoldOver(null, null);
                e.Handled = true;
                await DropSounds(paths, on);
            });
        }
    }

    static List<string> DragPaths(DragEventArgs e) =>
#pragma warning disable CS0618                          // (the launcher takes its mods the same way)
        e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
#pragma warning restore CS0618

    GameSound? RowSound(object? source) =>
        (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } item && _sList.IndexFromContainer(item) is >= 0 and var i && i < _sShown.Count ? _sShown[i] : null;

    void Held(DragEventArgs e, List<GameSound> on, Control over)
    {
        e.Handled = true;
        var paths = DragPaths(e);
        if (paths.Count == 0 || _sounds is null) { e.DragEffects = DragDropEffects.None; HoldOver(null, null); return; }
        if (over == _sList) Scroll(e);
        bool many = paths.Count > 1 || Directory.Exists(paths[0]);
        if (many)
        {
            HoldOver(null, over);
            e.DragEffects = DragDropEffects.Copy;
            Status(viewer: "drop: each file goes to the sound with its name");
            return;
        }
        _sDropName = Path.GetFileName(paths[0]);
        if (over == _sList) HoldOver(on.FirstOrDefault(), null); else HoldOver(null, on.Count > 0 ? over : null);
        bool can = on.Any(s => !Never(s));
        e.DragEffects = can ? DragDropEffects.Copy : DragDropEffects.None;
        Status(viewer: !can ? (on.Count == 0 ? "—" : "the game never plays this one") : on.Count == 1 ? $"drop: {Words(on[0])} becomes {_sDropName}" : $"drop: {on.Count} sounds become {_sDropName}");
    }

    /// <summary>Light up the row (or the player or the details) a file is held over; null for none.</summary>
    void HoldOver(GameSound? row, Control? area)
    {
        if (_sDropOn != row) { var was = _sDropOn; _sDropOn = row; if (was is not null) ShowRow(was); if (row is not null) ShowRow(row); }
        if (_sPlayerBox is { } p) p.BorderBrush = Brush.Parse(area == p ? "#4FA085" : "#392F22");
        if (_sPlayerBox is { } p2) p2.BorderThickness = new Thickness(area == p2 ? 1 : 0, 1, area == p2 ? 1 : 0, area == p2 ? 1 : 0);
        if (_sDetailsBox is Border d) d.BorderBrush = area == d ? Brush.Parse("#4FA085") : Brushes.Transparent;
        if (row is null && area is null && _stViewer.Text is { } v && v.StartsWith("drop")) Status(viewer: "ready");
    }

    /// <summary>Held near the top or the bottom of the list: it scrolls, so that any sound can be reached.</summary>
    void Scroll(DragEventArgs e)
    {
        if (_sList.FindDescendantOfType<ScrollViewer>() is not { } sv) return;
        double y = e.GetPosition(_sList).Y, h = _sList.Bounds.Height, edge = 40;
        double by = y < edge ? -(edge - y) : y > h - edge ? y - (h - edge) : 0;
        if (by != 0) sv.Offset = sv.Offset.WithY(Math.Clamp(sv.Offset.Y + by * 0.6, 0, Math.Max(0, sv.Extent.Height - sv.Viewport.Height)));
    }

    async Task DropSounds(List<string> paths, List<GameSound> on)
    {
        try
        {
            if (paths.Count == 0 || _sounds is null) return;
            if (paths.Count == 1 && File.Exists(paths[0]))
            {
                if (on.Count == 0) { Toast("Drop it on a sound in the list."); return; }
                await ReplaceSounds(on, paths[0]);
            }
            else await ReplaceByName(paths);
        }
        catch (Exception e) { Toast("could not use it: " + e.Message); App.Log("drop sounds", e); }
    }

    // ── replacing, and putting back ───────────────────────────────────────────────────────────

    /// <summary>The sounds get the one in <paramref name="path"/>. Those the game never plays are left out, and said.</summary>
    async Task ReplaceSounds(List<GameSound> l, string path)
    {
        var never = l.Where(Never).ToList();
        l = [.. l.Where(s => !Never(s))];
        if (l.Count == 0)
        {
            Toast(never.Count == 1 ? $"The game never plays {Words(never[0])}, so a new sound for it would change nothing." : "The game never plays these sounds, so new ones would change nothing.");
            return;
        }
        var file = Path.GetFileName(path);
        Status(viewer: "reading " + file + "…");
        Pcm raw; byte[] bytes;
        try { (raw, bytes) = await Task.Run(() => (AudioDecode.Read(path), File.ReadAllBytes(path))); }
        catch (Exception e) { Toast($"{file} could not be used: {e.Message}"); App.Log("new sound " + file, e); return; }
        finally { Status(viewer: "ready"); }
        var said = new List<string>();
        var made = await Task.Run(() => l.Select(s => (s, New: MakeNew(s, raw, file, bytes, file, said))).ToList());
        foreach (var (s, n) in made) if (n is not null) _newSounds[s.Name] = n;
        var done = made.Where(m => m.New is not null).Select(m => m.s).ToList();
        if (done.Count > 0) SoundsChanged(done);
        var line = done.Count == 0 ? "" : done.Count == 1 ? $"{Words(done[0])} is now {file} in your mod." : $"{done.Count} sounds are now {file} in your mod.";
        if (done.Count > 0) line += " Mod Builder exports it.";
        if (never.Count > 0) line += $" {never.Count} the game never plays {(never.Count == 1 ? "was" : "were")} left out.";
        if (said.Count > 0) line += " " + said[0];
        Toast(line.Trim());
    }

    /// <summary>
    /// The new sound as the game will have it, or null (and why in <paramref name="said"/>). Kept by the project: the file, or the
    /// .wav when that is smaller.
    /// </summary>
    static NewSound? MakeNew(GameSound s, Pcm raw, string file, byte[] bytes, string keptAs, List<string> said)
    {
        if (raw.Frames == 0) { lock (said) said.Add($"There is no sound in {file}."); return null; }
        if (raw.Seconds > LongestSound) { lock (said) said.Add($"{file} is longer than {LongestSound / 60} minutes."); return null; }
        var p = Wav.Fit(raw, s.Data("").Channels);
        long size = p.Data.LongLength * 2;
        if (!s.Streamed && size > SoundSwap.MaxInMemory)
        {
            double most = SoundSwap.MaxInMemory / (2.0 * p.Channels * p.Rate);
            lock (said) said.Add($"{Words(s)} stays in memory with its level, so it can be at most {Long(most)} long; {file} is {Long(p.Seconds)}.");
            return null;
        }
        if (size + 44 < bytes.Length) return new NewSound(file, p, Wav.Write(p), "new.wav");
        return new NewSound(file, p, bytes, keptAs);
    }

    /// <summary>Several files, or a folder of them: each goes to the sound with its name (as Export as WAV names them).</summary>
    async Task ReplaceByName(List<string> paths)
    {
        var files = new List<string>();
        foreach (var p in paths)
            if (Directory.Exists(p)) files.AddRange(Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Where(IsSoundFile).Order(StringComparer.OrdinalIgnoreCase));
            else if (File.Exists(p)) files.Add(p);
        if (files.Count == 0) { Toast("There are no sound files in that."); return; }
        var (pairs, missed) = ByName(files);
        var said = new List<string>();
        var done = new List<GameSound>();
        int at = 0;
        foreach (var (s, f) in pairs)
        {
            Status(viewer: $"reading {++at} of {pairs.Count}…");
            var file = Path.GetFileName(f);
            try
            {
                var n = await Task.Run(() => { var b = File.ReadAllBytes(f); return MakeNew(s, AudioDecode.Read(f), file, b, file, said); });
                if (n is not null) { _newSounds[s.Name] = n; done.Add(s); }
            }
            catch (Exception e) { said.Add($"{file}: {e.Message}"); }
        }
        Status(viewer: "ready");
        if (done.Count > 0) SoundsChanged(done);
        var line = done.Count == 0 ? "No sound was replaced." : $"{done.Count} {(done.Count == 1 ? "sound" : "sounds")} replaced in your mod.";
        if (missed.Count > 0) line += (missed.Count == 1 ? " 1 file has no sound of its name: " : $" {missed.Count} files have no sound of their name: ") + $"{string.Join(", ", missed.Take(4))}{(missed.Count > 4 ? "…" : "")}.";
        if (said.Count > 0) line += " " + said[0] + (said.Count > 1 ? $" (and {said.Count - 1} more)" : "");
        Toast(line);
    }

    static bool IsSoundFile(string f) => AudioDecode.Patterns.Any(p => f.EndsWith(p[1..], StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Which sound each file is for: the one whose name it has (a language or a number an export added comes off). Where
    /// several have that name, the folders the file is in decide, and else the ones in the list now.
    /// </summary>
    (List<(GameSound Sound, string File)> Pairs, List<string> Missed) ByName(List<string> files)
    {
        static string Key(string t) => FbxFile.SafeName(t).ToLowerInvariant();
        var byTitle = _sounds!.GroupBy(s => Key(s.Title)).ToDictionary(g => g.Key, g => g.ToList());
        var languages = string.Join("|", GameSounds.Languages.Select(l => Regex.Escape(l.Label)));
        var pairs = new List<(GameSound, string)>();
        var missed = new List<string>();
        var taken = new HashSet<GameSound>();
        foreach (var f in files)
        {
            var name = Path.GetFileName(f);
            var t = Regex.Replace(Path.GetFileNameWithoutExtension(f), $@" \(({languages})\)$| \d+$", "");
            if (!byTitle.TryGetValue(Key(t), out var c)) { missed.Add(name); continue; }
            if (c.Count > 1)
            {
                var dirs = (Path.GetDirectoryName(f) ?? "").Split('\\', '/').Select(Key).ToList();
                var by = c.Where(s => s.Folder.Split('/').Select(Key).ToList() is var parts && parts.Count <= dirs.Count && dirs.Skip(dirs.Count - parts.Count).SequenceEqual(parts)).ToList();
                if (by.Count == 1) c = by;
                else if (c.Where(_sShown.Contains).ToList() is [var shown]) c = [shown];
            }
            if (c.Count != 1) { missed.Add(name + " (more than one sound has that name)"); continue; }
            if (!taken.Add(c[0])) continue;
            pairs.Add((c[0], f));
        }
        return (pairs, missed);
    }

    void PutBack(List<GameSound> l)
    {
        var back = l.Where(s => _newSounds.Remove(s.Name)).ToList();
        if (back.Count == 0) return;
        SoundsChanged(back);
        Toast(back.Count == 1 ? $"{Words(back[0])} is the game's own again." : $"{back.Count} sounds are the game's own again.");
    }

    async Task ReplaceWithPicker(List<GameSound> l)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = l.Count == 1 ? $"A new sound for {Words(l[0])}" : $"A new sound for {l.Count:N0} sounds", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Sounds") { Patterns = AudioDecode.Patterns }, new FilePickerFileType("All files") { Patterns = ["*"] }],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } p) await ReplaceSounds(l, p);
        }
        catch (Exception e) { Toast("could not use it: " + e.Message); App.Log("replace sound", e); }
    }

    /// <summary>After sounds got new ones (or their own back): the rows, the Replaced folder, the details, the player, the project.</summary>
    void SoundsChanged(List<GameSound> changed)
    {
        EnsureProject();
        _levelDirty = true;
        foreach (var s in changed) ShowRow(s);
        ReplacedFolder();
        ShowSoundDetails();
        if (_sNow is { } now && changed.Contains(now)) _ = LoadSound(now, _player.Playing || _sAuto.IsChecked == true);
        AudioHeader();
    }

    void AudioHeader()
    {
        if (_mode != "audio") return;
        if (_projRoot is null) Project("Audio", "BROWSING");
        else Project(ProjTitle, (_levelDirty ? "UNSAVED" : "SAVED") + (_newSounds.Count == 0 ? "" : $" · {_newSounds.Count} NEW SOUND{(_newSounds.Count == 1 ? "" : "S")}"));
    }

    /// <summary>"Replaced", right under All sounds, while there is any.</summary>
    void ReplacedFolder()
    {
        if (_sounds is null || _sTree.Count == 0) return;
        int n = _sounds.Count(s => _newSounds.ContainsKey(s.Name));
        int at = _sTree.ToList().FindIndex(f => f.Path == NewFolder);
        bool picked = at >= 0 && _sFolders.SelectedIndex == at;
        if (n == 0)
        {
            if (at < 0) return;
            if (picked) _sFolders.SelectedIndex = 0;
            _sTree.RemoveAt(at);
            return;
        }
        if (at >= 0 && _sTree[at].Count == n) { if (picked) FillSounds(); return; }
        var f = new SoundFolder(NewFolder, "Replaced", 0, n, false);
        if (at >= 0) _sTree[at] = f; else _sTree.Insert(1, f);
        if (picked) { _sFolders.SelectedIndex = at; FillSounds(); }
    }

    // ── the project keeps them ────────────────────────────────────────────────────────────────

    JsonArray ProjectSounds() =>
        new([.. _newSounds.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(kv => (JsonNode?)new JsonObject
        {
            ["name"] = kv.Key, ["file"] = kv.Value.File, ["as"] = kv.Value.KeptAs, ["data"] = Convert.ToBase64String(kv.Value.Kept),
        })]);

    /// <summary>A project's new sounds, made again from what it keeps.</summary>
    async Task<int> RestoreProjectSounds(JsonObject root)
    {
        var had = _sounds?.Where(s => _newSounds.ContainsKey(s.Name)).ToList() ?? [];
        _newSounds.Clear();
        var list = (root["sounds"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (list.Count > 0) await EnsureSoundData();
        var byName = _sounds?.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase) ?? [];
        var said = new List<string>();
        foreach (var j in list)
        {
            string name = j["name"]?.ToString() ?? "", file = j["file"]?.ToString() ?? "sound", keptAs = j["as"]?.ToString() ?? file;
            if (!byName.TryGetValue(name, out var s)) { said.Add($"{file}: this game has no sound {name}"); continue; }
            if (UriBytes(j["data"]?.ToString()) is not { } data) { said.Add($"{file}: not in the project"); continue; }
            try { if (await Task.Run(() => MakeNew(s, AudioDecode.Read(data, keptAs), file, data, keptAs, said)) is { } n) _newSounds[s.Name] = n; }
            catch (Exception e) { said.Add($"{file}: {e.Message}"); }
        }
        foreach (var s in had.Concat(_sounds?.Where(s => _newSounds.ContainsKey(s.Name)) ?? [])) ShowRow(s);
        ReplacedFolder();
        if (_soundView is not null) ShowSoundDetails();
        if (said.Count > 0) Toast($"{said.Count} of the project's new sounds could not be made again: {said[0]}");
        return _newSounds.Count;
    }

    /// <summary>For Mod Builder: each new sound as the .wav that goes into the mod.</summary>
    List<SoundExport> CollectSoundExports() =>
        [.. _newSounds.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(kv => new SoundExport(kv.Key, kv.Value.File, Wav.Write(kv.Value.Pcm)))];

    static string SoundWords(string name)
    {
        var t = name[(name.LastIndexOf('/') + 1)..];
        return (t.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t).Replace('_', ' ');
    }
}
