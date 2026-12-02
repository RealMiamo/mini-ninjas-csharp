using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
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
        ShowTargetScene(frame);
        var size = info.Max - info.Min;
        _sVerts.Text = "—";
        _sTris.Text = $"{info.Tris:N0}";
        _sSize.Text = $"{size.X / 100:0.00} × {size.Y / 100:0.00} × {size.Z / 100:0.00} m";
        _sArchive.Text = t.Group == "Gear" ? "gear" : "character";
        ShowTargetDetails(t, info);
    }

    /// <summary>A target's mesh in the view (cached), with any replacement textures already on it.</summary>
    async Task<SceneView.MeshInfo?> LoadTarget(PyTarget t)
    {
        var key = TargetKey(t.Key);
        bool fresh = !_mView.HasMesh(key);
        var png = new Dictionary<string, byte[]>();
        var info = await LoadParts(_mView, key, () => _api.TargetParts(t.Key), fresh ? png : null);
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

        LayersSection(t);

        _mDetails.Children.Add(Lab("Texture slots", 18));
        if (info.Groups.Count == 0) _mDetails.Children.Add(Hint("This target has no textures."));
        foreach (var slot in info.Groups) _mDetails.Children.Add(SlotRow(t, slot));
        _mDetails.Children.Add(WithTop(Hint("Import a picture onto a slot to reskin it — it shows on every target that uses the slot. A reskin keeps the slot's size and UV layout, so start from the saved original."), 10));
    }

    Control SlotRow(PyTarget t, string slot)
    {
        bool custom = _slotCustom.TryGetValue(slot, out var cpng);
        var png = custom ? cpng : _slotOriginal.GetValueOrDefault(slot);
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
        save.Click += async (_, _) => { if (png is not null) await SavePng(slot.Replace(' ', '_') + (custom ? "_custom" : "") + ".png", png); };
        reset.Click += (_, _) => ResetSlot(t, slot);
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0), Children = { imp, save, reset } };
        foreach (var b in buttons.Children) b.Margin = new Thickness(0, 0, 5, 0);

        var text = new StackPanel
        {
            Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = GroupName(t.Short, slot), FontSize = 12.5, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = state.Text + size, FontSize = 10.5, Foreground = state.Foreground }, buttons },
        };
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
            ApplySlotTexture(slot, bytes);
            Toast($"{GroupName(t.Short, slot)} reskinned with {Path.GetFileName(path)}");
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
        var orig = DecodePng(_slotOriginal.GetValueOrDefault(slot));
        _mView.SetGroupTexture("target:", slot, orig?.Rgba, orig?.W ?? 0, orig?.H ?? 0);
        Toast($"{GroupName(t.Short, slot)} is back to the game's texture");
        RefreshTargetPanel();
    }

    void RefreshTargetPanel()
    {
        BuildTargetCards();
        if (_target is { } k && PyStudio.Targets.FirstOrDefault(x => x.Key == k) is { } t && _mView.Info(TargetKey(k)) is { } info)
            ShowTargetDetails(t, info);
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
