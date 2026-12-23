using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Model Studio's TARGET SYSTEM, as in the Python studio: pick a ninja (a subject) and its targets
/// show as cards under the list, grouped Characters / Gear -- the whole character, the body alone,
/// each piece of gear. A target shows exactly its parts; its texture SLOTS can be swapped for your
/// own image (shown live on every target sharing the slot), saved out, or reset.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "we need our target system back".) The table is PyStudio.Targets, ported from
/// mod_studio.html's TARGETS/SUBJECTS by part index -- subjects.json holds the same 34 parts as its MODEL.
/// </remarks>
public partial class StudioWindow
{
    readonly StackPanel _targetBox = new() { IsVisible = false, Margin = new Thickness(0, 10, 0, 0) };
    string? _subject, _target;
    int _targetLoad;

    /// <summary>A slot's game texture (PNG), learnt the first time a target with it is loaded.</summary>
    readonly Dictionary<string, byte[]> _slotOriginal = [];
    /// <summary>A slot's replacement (PNG) -- what a reskin would ship.</summary>
    readonly Dictionary<string, byte[]> _slotCustom = [];
    readonly Dictionary<string, (byte[] Rgba, int W, int H)> _slotCustomRgba = [];

    /// <summary>
    /// Body slots drawn NON-MIRRORED (<see cref="Unmirror"/>): each side has its own half of the picture -- the top their left,
    /// the bottom their right turned over -- instead of both sides wearing the same places. Their meshes are shown cut down the
    /// middle, and their picture is a sheet (twice as tall as the game's; squashed to the game's size when it ships).
    /// </summary>
    readonly HashSet<string> _unmirrored = [];
    /// <summary>
    /// ⚠ STILL A TEST (the author 2026-12-23: "non mirrored version is only a test", "needs more cooking"): a release build
    /// (<c>-p:ShipBuild=true</c>) offers no Non-mirrored box and opens no project with it on.
    /// </summary>
#if SHIP_BUILD
    static readonly bool UnmirrorOffered = false;
#else
    static readonly bool UnmirrorOffered = true;
#endif
    /// <summary>The game's picture of a slot as a sheet (PNG), made once (read off the worker too).</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _sheetPng = new();
    /// <summary>A sheet set aside when its slot went back to mirrored (the one it became), so turning it on again gets it back.</summary>
    readonly Dictionary<string, (byte[] Sheet, byte[] Became)> _setAside = [];

    static string TargetKey(string target) => "target:" + target;

    /// <summary>A ninja was picked: show its targets and open its first.</summary>
    async Task OpenSubject(string subject)
    {
        _subject = subject;
        var first = PyStudio.TargetsOf(subject).FirstOrDefault();
        if (first is null) { _targetBox.IsVisible = false; return; }
        await SetTarget(_target is { } cur && PyStudio.Targets.Any(t => t.Key == cur && t.Subject == subject) ? cur : first.Key);
    }

    async Task SetTargetSafe(string key)
    {
        try { await SetTarget(key); }
        catch (Exception e) { Toast("could not show that target: " + e.Message); App.Log("SetTarget", e); }
    }

    async Task SetTarget(string key)
    {
        var t = PyStudio.Targets.First(x => x.Key == key);
        _target = key; _subject = t.Subject;
        BuildTargetCards();
        int ticket = ++_targetLoad; ++_meshLoad;
        Status(viewer: "loading…");
        var info = await LoadTarget(t);
        if (ticket != _targetLoad) return;
        Status(viewer: "ready", selected: t.Label);
        if (info is null) { Toast("that target could not be read: " + PyStudio.LastError); _mView.SetItems([], null); return; }
        _mView.FocusGroup = null;
        if (_selLayer is not null && _selLayer.Target != key) _selLayer = null;
        // body-only targets frame like their full character, so the body never seems to shift
        var frame = info;
        if (t.FrameFrom is { } ff && PyStudio.Targets.FirstOrDefault(x => x.Key == ff) is { } ft && await LoadTarget(ft) is { } fi)
        {
            if (ticket != _targetLoad) return;
            frame = fi;
        }
        _mView.Face(t.Group != "Gear");
        ShowTargetScene(frame);           // (its skeleton too: ShowTargetBones)
        var size = info.Max - info.Min;
        _sVerts.Text = "—";
        _sTris.Text = $"{info.Tris:N0}";
        _sSize.Text = $"{size.X / 100:0.00} × {size.Y / 100:0.00} × {size.Z / 100:0.00} m";
        _sArchive.Text = t.Group == "Gear" ? "gear" : "character";
        ShowTargetDetails(t, info);
        if (!_targetBones.ContainsKey(key)) _ = LoadTargetBones(t, ticket, info);
    }

    readonly Dictionary<string, CharBone[]> _targetBones = [];

    /// <summary>A target's skeleton, read after the target is on show (it takes the whole level to find).</summary>
    async Task LoadTargetBones(PyTarget t, int ticket, SceneView.MeshInfo info)
    {
        try
        {
            var levels = ModelLevels(); var assets = AssetsHere;
            var m = await Task.Run(() => GameModels.Target(assets, levels, t));
            if (m is null) return;
            _targetBones[t.Key] = m.Bones;
            if (ticket != _targetLoad || _target != t.Key) return;
            ShowTargetBones();
            RefreshTargetPanel();
        }
        catch (Exception e) { App.Log("target bones", e); }
    }

    /// <summary>A target's mesh in the view (cached), with any replacement textures already on it.</summary>
    async Task<SceneView.MeshInfo?> LoadTarget(PyTarget t)
    {
        var key = TargetKey(t.Key);
        // the ninjas are being read from the game right now (the first start, or a newer studio): what is on disk is the old one
        if (!_mView.HasMesh(key) && _gameDataTask is { } reading) { Status(viewer: "reading the game…"); await reading; }
        bool fresh = !_mView.HasMesh(key);
        var png = new Dictionary<string, byte[]>();
        var sides = _unmirrored.ToHashSet();
        var games = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
        var info = await LoadParts(_mView, key, () =>
        {
            var parts = _api.TargetParts(t.Key);
            if (parts is null || sides.Count == 0) return parts;
            // non-mirrored: cut down the middle as the launcher cuts the game's, wearing the game's picture as a sheet
            return [.. parts.Select(p =>
            {
                if (!sides.Contains(p.Group)) return p;
                if (p.Png is { } g) games.TryAdd(p.Group, g);
                return UnmirrorParts.Cut(p, p.Part >= 0 && UnmirrorParts.Stiff(p.Part)) with { Png = SheetOfGame(p.Group, p.Png) ?? p.Png };
            })];
        }, fresh ? png : null);
        foreach (var (slot, p) in games) _slotOriginal.TryAdd(slot, p);
        foreach (var (slot, p) in png) _slotOriginal.TryAdd(slot, p);
        if (info is not null && fresh)
            foreach (var slot in info.Groups)
                if (_slotCustomRgba.TryGetValue(slot, out var c)) _mView.SetGroupTexture(key, slot, c.Rgba, c.W, c.H);
        return info;
    }

    /// <summary>The Targets grid under the list: the subject's targets, grouped, the active one marked.</summary>
    void BuildTargetCards()
    {
        _targetBox.Children.Clear();
        if (_subject is null) { _targetBox.IsVisible = false; return; }
        _targetBox.IsVisible = true;
        foreach (var grp in PyStudio.TargetsOf(_subject).GroupBy(t => t.Group))
        {
            _targetBox.Children.Add(Lab(grp.Key, _targetBox.Children.Count == 0 ? 0 : 6));
            var wrap = new WrapPanel();
            foreach (var t in grp)
            {
                bool on = t.Key == _target, edited = TargetEdited(t);
                var badge = on ? "ACTIVE" : edited ? "EDITED" : t.Warn is not null ? "APPROX" : "";
                var card = new Button
                {
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new Grid
                            {
                                Height = 40, Background = Brush.Parse("#15120D"),
                                Children =
                                {
                                    new TextBlock { Text = t.Glyph, FontSize = 21, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                                    new TextBlock
                                    {
                                        Text = badge, FontSize = 8.5, FontWeight = FontWeight.Bold, Margin = new Thickness(5, 4),
                                        Foreground = Brush.Parse(on ? "#F3A488" : edited ? "#4FA085" : "#D69A34"),
                                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                                    },
                                },
                            },
                            new StackPanel
                            {
                                Margin = new Thickness(8, 5, 8, 6),
                                Children =
                                {
                                    new TextBlock { Text = t.Short, FontSize = 11.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new TextBlock { Text = PartsLabel(t), FontSize = 10, Foreground = Brush.Parse("#9C8C74") },
                                },
                            },
                        },
                    },
                };
                card.Classes.Add("card");
                if (on) card.Classes.Add("on");
                ToolTip.SetTip(card, t.Label);
                string k = t.Key;
                card.Click += async (_, _) => { if (k != _target) await SetTargetSafe(k); };
                var tt = t;
                ExportOnRightClick(card, () => [TargetItem(tt)]);
                wrap.Children.Add(card);
            }
            _targetBox.Children.Add(wrap);
        }
    }

    static string PartsLabel(PyTarget t) => t.Parts.Length == 1 ? "1 part" : $"{t.Parts.Length} parts";

    /// <summary>A target counts as edited when one of its slots has a replacement texture.</summary>
    bool TargetEdited(PyTarget t) =>
        _mView.Info(TargetKey(t.Key)) is { } i && i.Groups.Any(_slotCustom.ContainsKey);

    /// <summary>The right panel for a target: what it is, then its texture slots.</summary>
    void ShowTargetDetails(PyTarget t, SceneView.MeshInfo info)
    {
        _mDetails.Children.Clear();
        _mDetails.Children.Add(Lab("Target"));
        _mDetails.Children.Add(new TextBlock { Text = t.Label, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        _mDetails.Children.Add(Hint(t.Hint));
        if (t.Warn is not null)
        {
            var w = Hint("⚠ " + t.Warn); w.Foreground = Brush.Parse("#D69A34");
            _mDetails.Children.Add(WithTop(w, 6));
        }
        _mDetails.Children.Add(WithTop(Hint($"{info.Tris:N0} triangles · {_sSize.Text}"), 8));
        var export = Sbtn("Export as FBX…");
        export.Click += async (_, _) => await ExportSafe([TargetItem(t)]);
        _mDetails.Children.Add(WithTop(export, 8));
        _mDetails.Children.Add(WithTop(Hint("The game's model with its skeleton and the textures it wears here" + (_mLayers.Any(l => l.Target == t.Key) ? " — without the models you imported onto it." : ".")), 7));

        LayersSection(t);

        _mDetails.Children.Add(Lab("Texture slots", 18));
        if (info.Groups.Count == 0) _mDetails.Children.Add(Hint("This target has no textures."));
        foreach (var slot in info.Groups) _mDetails.Children.Add(SlotRow(t, slot));
        _mDetails.Children.Add(WithTop(Hint("Import a picture onto a slot to reskin it — it shows on every target that uses the slot. A reskin keeps the slot's size and UV layout, so start from the saved original."
            + (UnmirrorOffered && info.Groups.Any(g => Unmirror.WhoOf(g) is not null) ? " The game paints a ninja's two sides from the same places on the picture, so writing on one side reads backwards on the other: turn on Non-mirrored to give each side its own half." : "")), 10));
        if (_targetBones.TryGetValue(t.Key, out var bones) && bones.Length > 0) _mDetails.Children.Add(_mBones!.Panel());
    }

    Control SlotRow(PyTarget t, string slot)
    {
        bool custom = _slotCustom.TryGetValue(slot, out var cpng);
        var png = custom ? cpng : OriginalPng(slot);
        // the game's own picture as this target wears it: Suzume's sign black on her, red on its own (PyStudio.BlackOn)
        bool black = !custom && png is not null && OnWearer(t, slot);
        if (black) try { png = PyStudio.Blacked(png!); } catch (InvalidDataException) { black = false; }
        Bitmap? bmp = null;
        try { if (png is not null) { using var ms = new MemoryStream(png); bmp = new Bitmap(ms); } } catch { bmp = null; }

        var thumb = new Border
        {
            Width = 64, Height = 64, CornerRadius = new CornerRadius(6), ClipToBounds = true,
            BorderBrush = Brush.Parse(custom ? "#4FA085" : "#392F22"), BorderThickness = new Thickness(1), Background = Brush.Parse("#15120D"),
            Child = bmp is null ? new TextBlock { Text = "—", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                                : new Image { Source = bmp, Stretch = Stretch.UniformToFill },
        };
        var state = new TextBlock
        {
            Text = custom ? "replaced" : "original", FontSize = 10.5,
            Foreground = Brush.Parse(custom ? "#4FA085" : "#9C8C74"),
        };
        var size = bmp is null ? "" : $" · {bmp.PixelSize.Width} × {bmp.PixelSize.Height}";
        var imp = Sbtn("Import…"); ToolTip.SetTip(imp, "Replace this slot's texture with a PNG / JPG");
        var save = Sbtn("Save…"); ToolTip.SetTip(save, "Save this slot's texture as a PNG");
        var reset = Sbtn("Reset"); reset.IsVisible = custom; ToolTip.SetTip(reset, "Back to the game's texture");
        imp.Click += async (_, _) => await ImportSlotTexture(t, slot);
        save.Click += async (_, _) => { if (png is not null) await SavePng(slot.Replace(' ', '_') + (custom ? "_custom" : black ? "_Black" : "") + ".png", png); };
        reset.Click += (_, _) => ResetSlot(t, slot);
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0), Children = { imp, save, reset } };
        foreach (var b in buttons.Children) b.Margin = new Thickness(0, 0, 5, 0);

        var text = new StackPanel
        {
            Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = GroupName(t.Short, slot), FontSize = 12.5, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = state.Text + size, FontSize = 10.5, Foreground = state.Foreground }, buttons },
        };
        if (UnmirrorOffered && Unmirror.WhoOf(slot) is not null)
        {
            // NON-MIRRORED: each side its own half of the picture (launcher 2.8 and newer)
            bool on = _unmirrored.Contains(slot);
            var box = new CheckBox { Content = "Non-mirrored", IsChecked = on, FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0) };
            ToolTip.SetTip(box, "Each side of the ninja gets its own half of the picture, so writing and patterns read the right way on both.\n"
                              + "Top half = their left side. Bottom half = their right side, turned over so it reads the right way.\n"
                              + "Each half has half the height of detail. Needs launcher 2.8 or newer.");
            box.IsCheckedChanged += (_, _) => SetUnmirrored(slot, box.IsChecked == true);
            text.Children.Add(box);
            if (on) text.Children.Add(new TextBlock { Text = "top = their left · bottom = their right, turned over", FontSize = 10, Foreground = Brush.Parse("#9C8C74"), TextWrapping = TextWrapping.Wrap });
        }
        ToolTip.SetTip(thumb, slot);
        DockPanel.SetDock(thumb, Dock.Left);
        return new DockPanel { Margin = new Thickness(0, 0, 0, 10), Children = { thumb, text } };
    }

    async Task ImportSlotTexture(PyTarget t, string slot)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Texture for {GroupName(t.Short, slot)}", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"] }],
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            var bytes = await File.ReadAllBytesAsync(path);
            bool made = false;
            if (_unmirrored.Contains(slot) && DecodePng(ToPng(bytes)) is { } d && GameSize(slot) is { } gs && !Unmirror.IsSheet(d.W, d.H, gs.W, gs.H))
            {
                // painted for the game (one side's layout): on both halves, so it looks as it did until the bottom is painted
                bytes = MiniNinjas.Mods.Png.Encode(Unmirror.Sheet(ToRgba(d)));
                made = true;
            }
            ApplySlotTexture(slot, bytes);
            Toast($"{GroupName(t.Short, slot)} reskinned with {Path.GetFileName(path)}" + (made ? " — it was the game's shape, so it is on both halves now: paint the bottom half for their right side" : ""));
        }
        catch (Exception e) { Toast("could not use that picture: " + e.Message); App.Log("ImportSlotTexture", e); }
    }

    /// <summary>Put a picture on a slot: every loaded target with the slot shows it at once.</summary>
    internal bool ApplySlotTexture(string slot, byte[] image)
    {
        // anything Avalonia can decode is kept as PNG, so saving and shipping it is uniform
        byte[] png;
        using (var ms = new MemoryStream(image))
        using (var bmp = new Bitmap(ms))
        using (var outMs = new MemoryStream()) { bmp.Save(outMs); png = outMs.ToArray(); }
        if (DecodePng(png) is not { } rgba) { Toast("that picture could not be read"); return false; }
        _slotCustom[slot] = png;
        _slotCustomRgba[slot] = rgba;
        _levelDirty = true;
        _mView.SetGroupTexture("target:", slot, rgba.Rgba, rgba.W, rgba.H);
        RefreshTargetPanel();
        return true;
    }

    void ResetSlot(PyTarget t, string slot)
    {
        _slotCustom.Remove(slot);
        _slotCustomRgba.Remove(slot);
        _levelDirty = true;
        ShowGamePicture(slot, OriginalPng(slot));
        Toast($"{GroupName(t.Short, slot)} is back to the game's texture");
        RefreshTargetPanel();
    }

    void RefreshTargetPanel()
    {
        BuildTargetCards();
        if (_target is { } k && PyStudio.Targets.FirstOrDefault(x => x.Key == k) is { } t && _mView.Info(TargetKey(k)) is { } info)
            ShowTargetDetails(t, info);
    }

    // ── non-mirrored ────────────────────────────────────────────────────────────────────────

    /// <summary>What a slot shows when it has no reskin: the game's picture, or its sheet when the slot is non-mirrored.</summary>
    byte[]? OriginalPng(string slot)
    {
        var game = _slotOriginal.GetValueOrDefault(slot);
        return _unmirrored.Contains(slot) ? SheetOfGame(slot, game) ?? game : game;
    }

    /// <summary>
    /// A slot back to the game's picture on every target that shows it: black on the ninja who wears it where the game draws it
    /// so (<see cref="PyStudio.BlackOn"/>: Suzume's own sign; on its own it is the picture's red).
    /// </summary>
    void ShowGamePicture(string slot, byte[]? png)
    {
        var orig = DecodePng(png);
        _mView.SetGroupTexture("target:", slot, orig?.Rgba, orig?.W ?? 0, orig?.H ?? 0);
        if (png is null || !PyStudio.BlackOn.ContainsKey(slot)) return;
        (byte[] Rgba, int W, int H)? black = null;
        foreach (var t in PyStudio.Targets)
        {
            var key = TargetKey(t.Key);
            if (!_mView.HasMesh(key) || _mView.Info(key) is not { } info || !info.Groups.Contains(slot) || !OnWearer(t, slot)) continue;
            try { black ??= DecodePng(PyStudio.Blacked(png)); }
            catch (InvalidDataException) { return; }
            if (black is { } b) _mView.SetGroupTexture(key, slot, b.Rgba, b.W, b.H);
        }
    }

    /// <summary>Whether this target shows the slot on the ninja who wears it, where the game draws its own picture black (<see cref="PyStudio.BlackOn"/>).</summary>
    bool OnWearer(PyTarget t, string slot) =>
        PyStudio.BlackOn.TryGetValue(slot, out var wearer) && _mView.Info(TargetKey(t.Key)) is { } info && info.Groups.Contains(wearer);

    /// <summary>The game's picture of a slot as a sheet: on both halves, the bottom turned over -- it looks just as the game's.</summary>
    byte[]? SheetOfGame(string slot, byte[]? game)
    {
        if (game is null) return null;
        if (_sheetPng.TryGetValue(slot, out var s)) return s;
        if (DecodePng(game) is not { } d) return null;
        return _sheetPng[slot] = MiniNinjas.Mods.Png.Encode(Unmirror.Sheet(ToRgba(d)));
    }

    /// <summary>The size of the game's picture of a slot, once a target with it has been shown.</summary>
    (int W, int H)? GameSize(string slot) => DecodePng(_slotOriginal.GetValueOrDefault(slot)) is { } d ? (d.W, d.H) : null;

    static MiniNinjas.Mods.Rgba ToRgba((byte[] Rgba, int W, int H) d)
    {
        var r = new MiniNinjas.Mods.Rgba(d.W, d.H);
        d.Rgba.AsSpan(0, Math.Min(d.Rgba.Length, r.Pixels.Length)).CopyTo(r.Pixels);
        return r;
    }

    /// <summary>A project's non-mirrored slots (none for a new one): the meshes whose drawing changes are read again.</summary>
    void RestoreUnmirrored(IEnumerable<string> slots)
    {
        var want = slots.ToHashSet();
        if (want.SetEquals(_unmirrored)) return;
        var changed = want.Concat(_unmirrored).Where(s => want.Contains(s) != _unmirrored.Contains(s)).ToHashSet();
        _unmirrored.Clear(); _unmirrored.UnionWith(want);
        foreach (var t in PyStudio.Targets)
            if (_mView.Info(TargetKey(t.Key)) is { } i && i.Groups.Any(changed.Contains)) _mView.Forget(TargetKey(t.Key));
        if (_target is { } k) _ = SetTargetSafe(k);
    }

    /// <summary>Turn a body slot's non-mirrored drawing on or off: its reskin goes with it, and its meshes are read again.</summary>
    void SetUnmirrored(string slot, bool on)
    {
        if (on == _unmirrored.Contains(slot)) return;
        if (on) _unmirrored.Add(slot); else _unmirrored.Remove(slot);
        _levelDirty = true;
        string note = "";
        if (_slotCustom.TryGetValue(slot, out var cur) && DecodePng(cur) is { } d)
        {
            byte[] next;
            if (on)
            {
                if (_setAside.Remove(slot, out var kept) && kept.Became.AsSpan().SequenceEqual(cur)) { next = kept.Sheet; note = " — your sheet is back"; }
                else if (GameSize(slot) is { } gs && Unmirror.IsSheet(d.W, d.H, gs.W, gs.H)) next = cur;
                else { next = MiniNinjas.Mods.Png.Encode(Unmirror.Sheet(ToRgba(d))); note = " — your picture is on both halves: paint the bottom half for their right side"; }
            }
            else
            {
                next = MiniNinjas.Mods.Png.Encode(Unmirror.Top(ToRgba(d)));
                _setAside[slot] = (cur, next);
                note = " — your picture's top half (their left) is used on both sides now; turn it back on to get the bottom half back";
            }
            if (DecodePng(next) is { } nd) { _slotCustom[slot] = next; _slotCustomRgba[slot] = nd; }
        }
        // every loaded target with the slot is read again (cut down the middle, or whole); the one on show at once
        foreach (var t in PyStudio.Targets)
            if (_mView.Info(TargetKey(t.Key)) is { } i && i.Groups.Contains(slot)) _mView.Forget(TargetKey(t.Key));
        Toast($"{GroupName("", slot)} ({slot}) is {(on ? "non-mirrored" : "mirrored, as in the game")}{note}");
        if (_target is { } k) _ = SetTargetSafe(k);
        else RefreshTargetPanel();
    }

    async Task SavePng(string suggested, byte[] png)
    {
        try
        {
            var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save texture", SuggestedFileName = suggested, DefaultExtension = "png",
                FileTypeChoices = [new FilePickerFileType("PNG image") { Patterns = ["*.png"] }],
            });
            if (f?.TryGetLocalPath() is { } path) { await File.WriteAllBytesAsync(path, png); Toast("Saved " + Path.GetFileName(path)); }
        }
        catch (Exception e) { Toast("could not save it: " + e.Message); }
    }
}
