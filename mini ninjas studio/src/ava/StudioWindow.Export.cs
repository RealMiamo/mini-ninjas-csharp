using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Export to FBX from anywhere a model is listed: Model Studio's rows, a ninja's target cards, the Level
/// Editor's palette. One model asks for a file, several ask for a folder; the textures go inside each
/// file and into a "textures" folder beside them.
/// </summary>
/// <remarks>
/// (the author 2026-12-15: "i want too be able too export models as fbx with texture and skeleton + bones" /
/// "rightclick on any asset too export it as fbx" / "select multiple assets at once".) Nothing in the
/// chosen folder is written over when several go into it: a name that is taken gets a number.
/// </remarks>
public partial class StudioWindow
{
    /// <summary>One model to write: its file's name, the level it is read from (a batch reads each level once) and how to read it.</summary>
    sealed record ExportItem(string Name, string Level, Func<ModelData?> Read);

    readonly TextBlock _expText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar _expBar = new() { IsVisible = false, Minimum = 0, Maximum = 1 };
    readonly Button _expGo = Sbtn("Export as FBX…"), _expClear = Sbtn("Clear"), _expStop = Sbtn("Stop"), _expOpen = Sbtn("Open folder");
    readonly Border _expBox = new()
    {
        IsVisible = false, Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(11, 9), CornerRadius = new CornerRadius(8),
        Background = Brush.Parse("#272016"), BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(1),
    };
    CancellationTokenSource? _exporting;
    string? _expFolder;

    Control BuildExportBox()
    {
        _expBar.Classes.Add("bar");
        _expGo.Click += async (_, _) => await ExportSafe(Picked());
        _expClear.Click += (_, _) => { _expFolder = null; _meshList.Selection.Clear(); PickedChanged(); };
        _expStop.Click += (_, _) => _exporting?.Cancel();
        _expOpen.Click += (_, _) =>
        {
            if (_expFolder is not { } f || !Directory.Exists(f)) return;
            try { Process.Start(new ProcessStartInfo(f) { UseShellExecute = true }); } catch (Exception e) { Toast(e.Message); }
        };
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0), Children = { _expGo, _expOpen, _expStop, _expClear } };
        foreach (var b in buttons.Children) b.Margin = new Thickness(0, 0, 6, 0);
        _expBox.Child = new StackPanel { Children = { _expText, _expBar, buttons } };
        PickedChanged();
        return _expBox;
    }

    /// <summary>The box under the list: how many are picked, an export on its way, or where it went.</summary>
    void PickedChanged()
    {
        if (_exporting is not null) return;
        int n = _meshList.Selection.Count < 2 ? 0 : Picked().Count;
        if (n >= 2) _expFolder = null;
        _expBox.IsVisible = n >= 2 || _expFolder is not null;
        _expBar.IsVisible = false; _expStop.IsVisible = false;
        _expGo.IsVisible = n >= 2; _expOpen.IsVisible = _expFolder is not null; _expClear.IsVisible = _expBox.IsVisible;
        if (n < 2) return;
        _expText.Text = $"{n:N0} selected";
        _expGo.Content = $"Export {n:N0} as FBX…";
    }

    ContextMenu? _openMenu;

    /// <summary>The right-click menu for these rows.</summary>
    ContextMenu ExportMenu(List<Row> rows)
    {
        var menu = new ContextMenu();
        var one = new MenuItem { Header = rows.Count == 1 ? "Export as FBX…" : $"Export {rows.Count:N0} as FBX…" };
        one.Click += async (_, _) => await ExportSafe(rows);
        menu.Items.Add(one);
        if (rows is [{ Kind: "subject" } n] && PyStudio.TargetsOf(n.Key).ToList() is { Count: > 1 } all)
        {
            var parts = new MenuItem { Header = $"Export all {all.Count} targets as FBX…" };
            parts.Click += async (_, _) => await ExportSafe([.. all.Select(TargetItem)]);
            menu.Items.Add(parts);
        }
        return menu;
    }

    /// <summary>A right-click menu with one line, "Export as FBX…" (or how many), made when it is asked for.</summary>
    void ExportOnRightClick(Control c, Func<List<ExportItem>> items)
    {
        c.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            var l = items();
            if (l.Count == 0) return;
            var go = new MenuItem { Header = l.Count == 1 ? "Export as FBX…" : $"Export {l.Count:N0} as FBX…" };
            go.Click += async (_, _) => await ExportSafe(l);
            (_openMenu = new ContextMenu { Items = { go } }).Open(c);
        };
    }

    ExportItem TargetItem(PyTarget t)
    {
        var levels = ModelLevels();
        var custom = new Dictionary<string, byte[]>(_slotCustom);             // with the pictures you put on it
        // a non-mirrored body is cut down the middle, wearing its sheet (the game's picture on both halves if it has no reskin)
        var sides = _unmirrored.ToHashSet();
        foreach (var s in sides) if (!custom.ContainsKey(s) && OriginalPng(s) is { } sheet) custom[s] = sheet;
        return new(t.Label, "", () => GameModels.Target(AssetsHere, levels, t, custom, sides));
    }

    ExportItem RowItem(Row r) => new(
        r.Kind == "subject" ? PyStudio.TargetsOf(r.Key).First().Label : r.Text.Trim(),
        r.Kind == "mesh" ? r.Zip : r.Asset is { } a ? GameModels.LevelOf(ModelLevels(), a) : "", Reader(r));

    Task ExportSafe(List<Row> rows) => ExportSafe([.. rows.Select(RowItem)]);

    async Task ExportSafe(List<ExportItem> items)
    {
        try
        {
            if (items.Count == 0) return;
            if (_exporting is not null) { Toast("An export is already running."); return; }
            if (items.Count == 1)
            {
                var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Export as FBX", SuggestedFileName = FbxFile.SafeName(items[0].Name) + ".fbx", DefaultExtension = "fbx",
                    FileTypeChoices = [new FilePickerFileType("FBX model") { Patterns = ["*.fbx"] }],
                });
                if (f?.TryGetLocalPath() is { } path) await Export(items, Path.GetDirectoryName(path)!, path);
                return;
            }
            var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Folder for {items.Count:N0} FBX files", AllowMultiple = false });
            if (dirs.Count > 0 && dirs[0].TryGetLocalPath() is { } dir) await Export(items, dir, null);
        }
        catch (Exception e) { Toast("could not export: " + e.Message); App.Log("Export", e); }
    }

    /// <summary>Write them, off the UI thread. Returns how many were written and what went wrong with the rest.</summary>
    async Task<(int Done, List<string> Failed)> Export(List<ExportItem> items, string dir, string? single)
    {
        var stop = _exporting = new CancellationTokenSource();
        _expFolder = null;
        _expBox.IsVisible = true; _expBar.IsVisible = true; _expBar.Value = 0;
        _expStop.IsVisible = items.Count > 1; _expGo.IsVisible = _expOpen.IsVisible = _expClear.IsVisible = false;
        _expText.Text = items.Count == 1 ? $"Exporting {items[0].Name.Replace('_', ' ')}…" : $"Exporting {items.Count:N0} models…";
        Status(viewer: "exporting…");
        int done = 0, at = 0; var failed = new List<string>();
        try
        {
            await Task.Run(() =>
            {
                var said = Stopwatch.StartNew();
                foreach (var it in items.OrderBy(i => i.Level, StringComparer.OrdinalIgnoreCase))
                {
                    if (stop.IsCancellationRequested) return;
                    try
                    {
                        var m = it.Read() ?? throw new InvalidOperationException("there is nothing to draw in it");
                        var path = single;
                        if (path is null)
                        {
                            var stem = FbxFile.SafeName(it.Name);
                            path = Path.Combine(dir, stem + ".fbx");
                            for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{stem} {n}.fbx");
                        }
                        FbxFile.Write(m, path, Path.Combine(dir, "textures"));
                        done++;
                    }
                    catch (Exception e)
                    {
                        failed.Add($"{it.Name}: {e.Message}");
                        if (failed.Count <= 20) App.Log("export " + it.Name, e);
                        // a full disk, or a folder we may not write to: the rest would only fail the same way
                        if (e is UnauthorizedAccessException or IOException && failed.Count >= 3) return;
                    }
                    at++;
                    if (said.ElapsedMilliseconds < 120 && at < items.Count) continue;
                    said.Restart();
                    int now = at; var name = it.Name.Replace('_', ' ');
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_exporting != stop) return;
                        _expBar.Value = (double)now / items.Count;
                        if (items.Count > 1) _expText.Text = $"Exporting {now:N0} of {items.Count:N0} · {name}";
                    });
                }
            });
        }
        finally { _exporting = null; Status(viewer: "ready"); }
        var line = done == 0 ? "Nothing was exported" : items.Count == 1 ? $"{items[0].Name.Replace('_', ' ')} exported" : $"{done:N0} models exported";
        if (stop.IsCancellationRequested) line += " · stopped";
        if (failed.Count > 0) line += $" · {failed.Count:N0} could not be: {failed[0]}" + (failed.Count > 1 ? "…" : "");
        _expFolder = done > 0 ? dir : null;
        _expBox.IsVisible = true; _expClear.IsVisible = true; _expOpen.IsVisible = done > 0;
        _expGo.IsVisible = _expStop.IsVisible = _expBar.IsVisible = false;
        _expText.Text = line;
        Toast(line);
        return (done, failed);
    }

    /// <summary>A press and release of a mouse button on a control, as the app would get them (checks only: no real mouse moves).</summary>
    void Click(Control c, bool right, KeyModifiers mods)
    {
        var at = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), this) ?? default;
        var mouse = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var target = (this.InputHitTest(at) as Interactive) ?? c;
        var m = (RawInputModifiers)(int)mods;
        target.RaiseEvent(new PointerPressedEventArgs(target, mouse, this, at, 0, new PointerPointProperties(m | (right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton), right ? PointerUpdateKind.RightButtonPressed : PointerUpdateKind.LeftButtonPressed), mods));
        target.RaiseEvent(new PointerReleasedEventArgs(target, mouse, this, at, 0, new PointerPointProperties(m, right ? PointerUpdateKind.RightButtonReleased : PointerUpdateKind.LeftButtonReleased), mods, right ? MouseButton.Right : MouseButton.Left));
    }

    /// <summary>
    /// <c>--fbx-test &lt;folder&gt;</c>: the list filled, searched, picked over and exported as a click would, without
    /// the file pickers; what happened goes to the error log. For checks with nobody at the mouse.
    /// </summary>
    async Task ExportTest(string dir)
    {
        var log = new List<string>();
        try
        {
            ShowMode("model");
            for (int w = 0; w < 1800 && (_catalogueBuilding is not null || _gameDataTask is not null || _rows.Count == 0); w++) await Task.Delay(100);
            log.Add($"rows {_rows.Count}: {_mState.Text}; headings {string.Join(", ", _rows.Where(r => r.Kind == "header").Select(r => r.Text))}");
            int Find(string t) => _rows.FindIndex(r => r.Kind != "header" && r.Text.Trim() == t);
            foreach (var q in new[] { "samurai", "mushroom", "" })
            {
                _mSearch.Text = q; await Task.Delay(50);
                log.Add($"search \"{q}\": {_rows.Count(r => r.Kind != "header")} · {string.Join(", ", _rows.Where(r => r.Kind != "header").Take(8).Select(r => r.Text))}");
            }
            foreach (var t in (Program.Arg("--fbx-pick") ?? "Samurai (spear);Rabbit (grey);Hammer_Futo_01;Panda").Split(';'))
            {
                int i = Find(t);
                if (i < 0) { log.Add("no row " + t); continue; }
                _meshList.Selection.Select(i);
                for (int w = 0; w < 100 && _stViewer.Text != "ready"; w++) await Task.Delay(50);
                await Task.Delay(300);
                log.Add($"picked {t}: {_sTris.Text} tris, {_sVerts.Text} points, details: {string.Join(" | ", _mDetails.Children.OfType<DockPanel>().Select(p => string.Join("=", p.Children.OfType<TextBlock>().Reverse().Select(x => x.Text))))}; viewer {_mView.GlError ?? "ok"}");
            }
            log.Add($"box: {_expText.Text} [{_expGo.Content}] visible {_expBox.IsVisible}; menu: {string.Join(" / ", ExportMenu(Picked()).Items.OfType<MenuItem>().Select(m => m.Header))}");
            var r1 = await Export([.. Picked().Select(RowItem)], dir, null);
            log.Add($"exported {r1.Done}, failed [{string.Join("; ", r1.Failed)}]; box: {_expText.Text}");
            // the mouse itself, without one: presses handed to the rows
            _meshList.Selection.Clear();
            int first = _rows.FindIndex(r => r.Kind == "asset");
            _meshList.ScrollIntoView(0); await Task.Delay(400);
            string Names() => string.Join(", ", Picked().Select(r => r.Text));
            async Task Press(int i, bool right, KeyModifiers mods)
            {
                if (_meshList.ContainerFromIndex(i) is not { } c) { log.Add($"row {i} is not on screen"); return; }
                Click(c, right, mods);
                await Task.Delay(250);
            }
            await Press(first + 1, false, KeyModifiers.None); log.Add("left click: " + Names());
            await Press(first + 3, false, KeyModifiers.Control); log.Add("ctrl click: " + Names());
            await Press(first + 5, false, KeyModifiers.Shift); log.Add("shift click: " + Names());
            await Press(first + 4, true, KeyModifiers.None); log.Add($"right click in it: {Names()}; menu open {_openMenu?.IsOpen}: {(_openMenu?.Items[0] as MenuItem)?.Header}"); _openMenu?.Close();
            await Press(first, true, KeyModifiers.None); log.Add($"right click outside it: {Names()}; menu open {_openMenu?.IsOpen}: {(_openMenu?.Items[0] as MenuItem)?.Header}"); _openMenu?.Close(); _openMenu = null;
            await Press(_rows.FindIndex(r => r.Kind == "header"), true, KeyModifiers.None); log.Add($"right click on a heading: menu {(_openMenu is null ? "none" : "OPEN")}");
            await Task.Delay(1500);
            int ninja = _rows.FindIndex(r => r.Kind == "subject");
            _meshList.Selection.Clear(); _meshList.Selection.Select(ninja); await Task.Delay(1500);
            log.Add("ninja menu: " + string.Join(" / ", ExportMenu(Picked()).Items.OfType<MenuItem>().Select(m => m.Header)));
            var r2 = await Export([.. PyStudio.TargetsOf(_rows[ninja].Key).Select(TargetItem)], dir, null);
            log.Add($"targets exported {r2.Done}, failed [{string.Join("; ", r2.Failed)}]");
            if (Program.Arg("--fbx-archive") is { } stem)
            {
                _mBrowse.SelectedIndex = 1;
                await Task.Delay(100);
                int a = _archiveStems.FindIndex(s => s.StartsWith(stem, StringComparison.OrdinalIgnoreCase));
                _mArchive.SelectedIndex = a;
                for (int w = 0; w < 400 && (_rows.Count == 0 || !_rows[^1].Key.StartsWith(_archiveStems[a])); w++) await Task.Delay(50);
                log.Add($"archive {LevelLabel(_archiveStems[a])}: {_mState.Text}; generic names {_rows.Count(r => r.Kind == "mesh" && ModelNames.IsGeneric(r.Text))}; no texture {_rows.Count(r => r.Mesh is { Textured: false })}; first {string.Join(", ", _rows.Where(r => r.Kind == "mesh").Take(6).Select(r => r.Text + " [" + r.Sub + "]"))}");
                _meshList.Selection.SelectRange(1, 6); await Task.Delay(1200);
                var r3 = await Export([.. Picked().Select(RowItem)], dir, null);
                log.Add($"meshes exported {r3.Done}, failed [{string.Join("; ", r3.Failed)}]");
            }
            if (Program.Has("--fbx-palette"))
            try
            {
                ShowMode("level");
                for (int w = 0; w < 200 && _palShown.Count < 100; w++) await Task.Delay(100);
                _palSearch.Text = "barrel"; FilterPalette(); await Task.Delay(1200);
                log.Add($"palette \"barrel\": {_palShown.Count} tiles: {string.Join(", ", _palText.Take(8))}");
                int a = Enumerable.Range(0, _palShown.Count).First(p => _palShown[p] >= 0);
                string Tiles() => string.Join(", ", _palMulti.Order().Select(p => AssetIdAt(p)?.Name));
                Click(_tiles[a], true, KeyModifiers.None); await Task.Delay(600);
                log.Add($"right click on {AssetIdAt(a)?.Name}: menu open {_openMenu?.IsOpen}: {(_openMenu?.Items[0] as MenuItem)?.Header}; placing {(_ghost is null ? "nothing" : "SOMETHING")}"); _openMenu?.Close();
                Click(_tiles[a], false, KeyModifiers.Control); Click(_tiles[a + 2], false, KeyModifiers.Control); await Task.Delay(200); log.Add($"ctrl clicks: {Tiles()} · {_palState.Text}; placing {(_ghost is null ? "nothing" : "SOMETHING")}");
                Click(_tiles[a + 5], false, KeyModifiers.Shift); await Task.Delay(200); log.Add($"shift click: {Tiles()}");
                Click(_tiles[a + 2], true, KeyModifiers.None); await Task.Delay(300); log.Add($"right click: {(_openMenu?.Items[0] as MenuItem)?.Header}"); _openMenu?.Close();
                // (placing needs an open level: one with a name and nothing in it, never saved)
                var had = _levelName; _levelName ??= "click test";
                Click(_tiles[a], false, KeyModifiers.None);
                for (int w = 0; w < 60 && _ghost is null; w++) await Task.Delay(100);
                log.Add($"plain left click: placing {(_ghost is null ? "nothing" : AssetIdAt(a)?.Name)}, {_palMulti.Count} selected"); StopPlacing(); _levelName = had;
                Click(_tiles[a], false, KeyModifiers.Control); Click(_tiles[a + 2], false, KeyModifiers.Control); Click(_tiles[a + 4], false, KeyModifiers.Control);
                var r4 = await Export(PaletteItems(a + 2), dir, null); log.Add($"palette exported {r4.Done}, failed [{string.Join("; ", r4.Failed)}]");
            }
            catch (Exception e) { log.Add("FAILED " + e); }
        }
        catch (Exception e) { log.Add("FAILED " + e); }
        // --stay: the window left on a few picked rows, for a look at it
        if (Program.Has("--stay") && Program.Arg("--fbx-show") is { } show)
        {
            if (!Program.Has("--fbx-archive")) _mBrowse.SelectedIndex = 0;
            await Task.Delay(1000);
            _meshList.Selection.Clear();
            foreach (var t in show.Split(';'))
                if (_rows.FindIndex(r => r.Kind != "header" && r.Text.Trim().Contains(t)) is >= 0 and var i) { _meshList.Selection.Select(i); _meshList.ScrollIntoView(i); await Task.Delay(900); }
        }
        App.Log("fbx test", new Exception(string.Join(Environment.NewLine + "  ", log)));
    }
}
