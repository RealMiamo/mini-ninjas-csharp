using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Model Studio's default browse list: the NINJAS FIRST (Hiro, the Ninja Master, Futo, Suzume, Tora,
/// Kunoichi, Shun) -- each opening its targets -- then the named props -- the Python studio's subjects and entity
/// catalogue, copied in from it (Settings ▸ Python Mod Studio).
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "in mod studio tab i also need the default browse option where the ninjas show up
/// first prioritised".) The raw game-archive meshes stay as the second browse option.
/// </remarks>
public partial class StudioWindow
{
    readonly ComboBox _mBrowse = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly TextBox _mSearch = Inp("Search characters & entities…");
    readonly StackPanel _archiveBox = new();
    readonly TextBlock _mListLab = Lab("Ninjas & props", 16);

    /// <summary>One row of the named list: a header, a subject (a ninja) or an entity.</summary>
    sealed record Row(string Kind, string Key, string Text, string Sub);
    List<Row> _rows = [];

    void BrowseChanged()
    {
        bool archives = _mBrowse.SelectedIndex == 1;
        _archiveBox.IsVisible = archives;
        _targetBox.IsVisible = !archives && _subject is not null;
        _mSearch.IsVisible = !archives;
        _mListLab.Text = archives ? "MESHES" : "NINJAS & PROPS";
        if (archives) EnsureLibrary(FillArchives, s => SetHint(_mState, s, ""));
        else FillNamed();
    }

    /// <summary>Ninjas, then props -- filtered by the search box (gear is a target of its ninja).</summary>
    void FillNamed()
    {
        var q = (_mSearch.Text ?? "").Trim();
        bool Match(string t) => q.Length == 0 || t.Contains(q, StringComparison.OrdinalIgnoreCase);
        var subj = Call(_api.subjects());
        bool have = subj["have"]?.GetValue<bool>() == true;
        var ents = Call(_api.entities())["items"] as JsonArray ?? [];
        var rows = new List<Row>();
        if (have)
        {
            var ninjas = new List<Row>();
            foreach (var n in subj["items"] as JsonArray ?? [])
            {
                if (n is not JsonObject o || !Match(Str(o, "label"))) continue;
                var r = new Row("subject", Str(o, "key"), $"{Str(o, "glyph")}   {Str(o, "label")}", Str(o, "hint"));
                // gear is no longer its own row: it is a TARGET of its ninja (the Python studio's way)
                if (o["ninja"]?.GetValue<bool>() == true) ninjas.Add(r);
            }
            if (ninjas.Count > 0) { rows.Add(new Row("header", "", "NINJAS", "")); rows.AddRange(ninjas); }
        }
        var props = ents.OfType<JsonObject>().Where(o => Match(Str(o, "name")))
                        .Select(o => new Row("entity", Str(o, "id"), Str(o, "name"), $"{o["tris"]?.GetValue<int>() ?? 0:N0} tris")).ToList();
        if (props.Count > 0) { rows.Add(new Row("header", "", "PROPS", "")); rows.AddRange(props); }
        _rows = rows;
        _meshList.ItemsSource = rows.Select(RowControl).ToList();
        if (!have && ents.Count == 0)
            SetHint(_mState, "The ninjas and named props come from the Python Mod Studio — copy them in under Settings ▸ Python Mod Studio. (Game archives still work.)", "warn");
        else
            SetHint(_mState, $"{rows.Count(r => r.Kind == "subject")} ninjas · {props.Count} props", "ok");
        if (Program.StartTarget is { } st && PyStudio.Targets.FirstOrDefault(x => x.Key == st) is { } stt)
        {
            Program.StartTarget = null;
            _ = Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await SetTargetSafe(stt.Key);
                if (Program.ReskinSlot is { } rs && File.Exists(Program.ReskinImage)) ApplySlotTexture(rs, File.ReadAllBytes(Program.ReskinImage!));
                if (Program.ImportModel is { } im && File.Exists(im)) await ImportModelFile(stt, im);
                if (Program.ExportMod is { } ex)
                {
                    await Task.Delay(1500);
                    ShowMode("mod");
                    await ExportMod(ex);
                }
            });
        }
        else if (Program.StartModels && _meshList.SelectedIndex < 0) _meshList.SelectedIndex = rows.FindIndex(r => r.Kind != "header");
    }

    static Control RowControl(Row r)
    {
        if (r.Kind == "header")
        {
            var h = new TextBlock { Text = r.Text, Margin = new Thickness(0, 8, 0, 0), IsHitTestVisible = false };
            h.Classes.Add("lab");
            return h;
        }
        var sub = new TextBlock { Text = r.Sub, FontSize = 10.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(sub, Dock.Right);
        return new DockPanel
        {
            Children = { sub, new TextBlock { Text = r.Text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) } },
        };
    }

    async Task PickNamedSafe()
    {
        try { await PickNamed(); }
        catch (Exception e) { Toast("could not show that: " + e.Message); App.Log("PickNamed", e); }
    }

    async Task PickNamed()
    {
        int i = _meshList.SelectedIndex;
        if (i < 0 || i >= _rows.Count) return;
        var r = _rows[i];
        if (r.Kind == "header") { _meshList.SelectedIndex = -1; return; }
        if (r.Kind == "subject") { await OpenSubject(r.Key); return; }
        _subject = null; _targetBox.IsVisible = false;
        int ticket = ++_meshLoad;
        Status(viewer: "loading…");
        var key = r.Kind + ":" + r.Key;
        var info = await LoadParts(_mView, key, () => _api.EntityParts(r.Key), _shownPng);
        if (ticket != _meshLoad) return;
        Status(viewer: "ready", selected: r.Text.Trim());
        if (info is null) { Toast("that could not be read"); _mView.SetItems([], null); return; }
        _mView.ShowSingle(key);
        var size = info.Max - info.Min;
        _sVerts.Text = "—";
        _sTris.Text = $"{info.Tris:N0}";
        _sSize.Text = $"{size.X / 100:0.00} × {size.Y / 100:0.00} × {size.Z / 100:0.00} m";
        _sArchive.Text = "prop";
        _mDetails.Children.Clear();
        _mDetails.Children.Add(Lab("Prop"));
        _mDetails.Children.Add(new TextBlock { Text = r.Text.Trim(), FontSize = 14, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        if (r.Sub.Length > 0) _mDetails.Children.Add(Hint(r.Sub));
        _mDetails.Children.Add(WithTop(Hint($"{info.Tris:N0} triangles · {_sSize.Text}"), 10));
        _mDetails.Children.Add(WithTop(Hint("Place it in a level from the Level Editor's palette."), 10));
        ShowTargets(r.Text.Trim(), info);
    }

    /// <summary>Any geometry, read off a worker and handed to the view under a key (cached by key).</summary>
    internal async Task<SceneView.MeshInfo?> LoadGeometry(SceneView view, string key, Func<(float[] Positions, int[] Indices)?> read)
    {
        if (view.HasMesh(key)) return view.Info(key);
        var g = await Task.Run(read);
        return g is null ? null : view.AddMesh(key, g.Value.Positions, g.Value.Indices);
    }
}
