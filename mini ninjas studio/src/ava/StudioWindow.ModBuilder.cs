using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// MOD BUILDER: everything changed in Model Studio -- reskinned texture slots and models imported onto
/// mesh targets -- and the project's levels (see StudioWindow.LevelBake), written as one launcher
/// mod (the declarative format, see <see cref="ModExport"/>).
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "continue getting more features".) Same scope rule as the Python studio's Mod tab
/// ("Everything changed"): one mod carries every change at once, whichever target you are on.
/// </remarks>
public partial class StudioWindow
{
    Control? _modView;
    readonly TextBox _modName = Inp("my_mod"), _modAuthor = Inp("you"), _modVersion = Inp("1.0"), _modDesc = Inp("What it changes (optional — one is written for you)");
    readonly TextBox _modDir = Inp("", mono: true);
    readonly StackPanel _modSummary = new();
    readonly TextBlock _modResult = Hint("");
    readonly TextBlock _modFile = Hint("");

    Control BuildModBuilder()
    {
        var d = _api.ModDetails();
        _modName.Text = d["name"]?.ToString() ?? "my_mod";
        _modAuthor.Text = d["author"]?.ToString() ?? "";
        _modVersion.Text = d["version"]?.ToString() ?? "1.0";
        _modDesc.Text = d["description"]?.ToString() ?? "";
        _modDesc.AcceptsReturn = true; _modDesc.TextWrapping = TextWrapping.Wrap; _modDesc.MinHeight = 64;
        _modDir.Text = _api.ModsDir() ?? "";
        _modName.TextChanged += (_, _) => { UpdateModFile(); Project(_modName.Text ?? "", "mod"); };
        _modDir.TextChanged += (_, _) => UpdateModFile();

        Control Field(string label, Control box) => new StackPanel { Margin = new Thickness(0, 0, 0, 10), Children = { Lab(label), box } };
        var two = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*,12,110") };
        var fa = Field("Mod name", _modName); var fb = Field("Author", _modAuthor); var fc = Field("Version", _modVersion);
        Grid.SetColumn(fb, 2); Grid.SetColumn(fc, 4);
        two.Children.Add(fa); two.Children.Add(fb); two.Children.Add(fc);

        var browse = Sbtn("Browse…");
        browse.Click += async (_, _) =>
        {
            var f = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Where mods go (the launcher's mods folder)", AllowMultiple = false });
            if (f.Count > 0 && f[0].TryGetLocalPath() is { } p) { _modDir.Text = p; _api.SetModsDir(p); }
        };
        DockPanel.SetDock(browse, Dock.Right);
        browse.Margin = new Thickness(8, 0, 0, 0);
        var dirRow = new DockPanel { Children = { browse, _modDir } };

        var export = new Button { Content = "Export to launcher" }; export.Classes.Add("primary");
        export.Click += async (_, _) => await ExportMod(null);
        var saveAs = Sbtn("Save zip as…", small: false);
        saveAs.Click += async (_, _) =>
        {
            var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the mod", SuggestedFileName = ModExport.FileStem(_modName.Text ?? "") + "_mod.zip", DefaultExtension = "zip",
                FileTypeChoices = [new FilePickerFileType("Mod zip") { Patterns = ["*.zip"] }],
            });
            if (f?.TryGetLocalPath() is { } p) await ExportMod(p);
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { export, saveAs } };

        Border Card(params Control[] kids)
        {
            var sp = new StackPanel(); foreach (var k in kids) sp.Children.Add(k);
            var b = new Border { Child = sp, Padding = new Thickness(18), Margin = new Thickness(0, 0, 0, 14) };
            b.Classes.Add("float");
            return b;
        }
        var page = new StackPanel
        {
            MaxWidth = 760, Margin = new Thickness(24, 22),
            Children =
            {
                new TextBlock { Text = "Mod Builder", FontSize = 20, FontWeight = FontWeight.SemiBold },
                WithTop(Hint("Everything you changed goes into one mod: reskinned texture slots, models imported onto a target, new sounds (Audio), and the project's levels. The launcher builds it into the game when you install it."), 4),
                WithTop(Card(Lab("Mod details"), two, Field("Description", _modDesc)), 18),
                Card(Lab("Will export"), _modSummary),
                Card(Lab("Levels"), LevelsCardBody()),
                Card(Lab("Save to"), dirRow, WithTop(_modFile, 6), WithTop(buttons, 14), WithTop(_modResult, 10)),
            },
        };
        return new ScrollViewer { Content = page };
    }

    void ModBuilderActivated()
    {
        Project(_modName.Text ?? "", "mod");
        ProjectActions();
        FillModSummary();
        UpdateModFile();
        _ = RefreshLevelPacks();
        Status(viewer: "—", selected: "Mod Builder");
    }

    void UpdateModFile()
    {
        var dir = (_modDir.Text ?? "").Trim();
        _modFile.Text = dir.Length == 0
            ? "No launcher mods folder found — pick one, or use Save zip as…"
            : $"file: {Path.Combine(dir, ModExport.FileStem(_modName.Text ?? "") + "_mod.zip")}";
    }

    /// <summary>The "Will export" list: what ships, and what does not (and why).</summary>
    void FillModSummary()
    {
        _modSummary.Children.Clear();
        int n = 0;
        void Line(string glyph, string text, string colour)
        {
            _modSummary.Children.Add(new DockPanel
            {
                Margin = new Thickness(0, 0, 0, 6),
                Children = { new TextBlock { Text = glyph, Width = 22, Foreground = Brush.Parse(colour) }, new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap } },
            });
        }
        var bodies = BodyLayers();
        // (a ninja whose body is a model of your own wears its picture: their slot's reskin only colours Hiro's ribbon, else nothing)
        bool Bodied(string slot) => bodies.Any(b => b.Ninja.Slot == slot);
        foreach (var slot in _slotCustom.Keys.OrderBy(s => s))
        {
            if (Bodied(slot) && slot != "Hiro") { Line("ℹ", $"{GroupName("", slot)} reskin: left out — the body is your own model, which has its own picture", "#9C8C74"); continue; }
            if (ModExport.SlotSupported(slot)) { Line("▨", $"Reskin · {GroupName("", slot)} ({slot})", "#4FA085"); n++; }
            else Line("⚠", $"{slot}: the launcher can't reskin this slot yet — left out", "#D69A34");
        }
        foreach (var slot in _unmirrored.Order(StringComparer.Ordinal))
        {
            if (Bodied(slot)) { Line("ℹ", $"{GroupName("", slot)} non-mirrored: left out — the body is your own model, which has its own picture", "#9C8C74"); continue; }
            Line("◐", $"Non-mirrored · {GroupName("", slot)} ({slot})" + (_slotCustom.ContainsKey(slot) ? " — each side its own half of your picture" : " — no reskin yet: the game's picture on both halves, so it looks as before"), "#4FA085");
            n++;
        }
        var meshes = CollectMeshExports();
        foreach (var m in meshes)
        {
            var label = PyStudio.Targets.FirstOrDefault(t => t.Key == m.Target)?.Label ?? m.Target;
            Line("◆", $"Model · {label} ← {m.Source}" + (m.TexPng is not null ? " (with its texture)" : ""), "#F3A488");
            n++;
        }
        foreach (var (bn, bl) in bodies)
        {
            string who = bn.Name;
            Line("人", $"{who}'s body ← {bl.Name}" + (bl.Rig switch { "own" => $" (its own skeleton, fitted onto {who}'s)", "auto" => $" (a generated skeleton, fitted onto {who}'s)", _ => $" ({who}'s skeleton)" })
                       + (bn.Pack && bl.KeepPack ? ", backpack on" : "") + (bn.Ribbon && bl.Ribbon ? ", ribbon on" : ""), "#F3A488");
            n++;
            int more = BodyLayersOf(bn).Count - 1;
            if (more > 0) Line("ℹ", $"{more + 1} models on {who}: only one ships (the selected one, else the newest shown)", "#9C8C74");
            if (bn.Ribbon && _slotCustom.ContainsKey(bn.Slot)) Line("ℹ", $"Your {who} reskin is used for the ribbon only: the body wears your model's picture", "#9C8C74");
        }
        foreach (var l in _mLayers.Where(l => !ModExport.MeshTargets.Contains(l.Target) && !HiroBody.IsBody(l.Target)))
        {
            var label = PyStudio.Targets.FirstOrDefault(t => t.Key == l.Target)?.Short ?? l.Target;
            Line("⚠", $"{l.Name} on {label}: the launcher can't swap this mesh yet — left out", "#D69A34");
        }
        foreach (var (name, ns) in _newSounds.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            Line("♪", $"Sound · {SoundWords(name)} ← {ns.File}", "#7FDB94");
            n++;
        }
        foreach (var g in _mLayers.Where(l => ModExport.MeshTargets.Contains(l.Target)).GroupBy(l => l.Target).Where(g => g.Count() > 1))
            Line("ℹ", $"{g.Count()} models on {g.Key}: only one ships (the selected one, else the newest)", "#9C8C74");
        if (n == 0 && _projLevels.Count > 0)
            _modSummary.Children.Add(Hint("No reskins, models or sounds — the project's levels (below) are the mod."));
        else if (n == 0)
            _modSummary.Children.Add(Hint("Nothing yet — in Model Studio, pick a ninja, then import a picture onto a texture slot or a model onto a target. Or in Audio, drop a sound file on one of the game's sounds."));
        if (_newSounds.Count > 0 || bodies.Count > 0)
            _modSummary.Children.Add(WithTop(Hint((_newSounds.Count > 0 && bodies.Count > 0 ? "New sounds and bodies" : _newSounds.Count > 0 ? "New sounds" : bodies.Count > 1 ? "Bodies of your own" : "A body of your own") + " need launcher 2.8 or newer: an older one leaves them out."), 4));
        if (_unmirrored.Count > 0)
            _modSummary.Children.Add(WithTop(Hint("Non-mirrored ninjas need launcher 2.8 or newer: the mod asks for it."), 4));
    }

    async Task ExportMod(string? zipPath)
    {
        try
        {
            var name = (_modName.Text ?? "").Trim();
            if (name.Length == 0) { name = "my_mod"; _modName.Text = name; }
            if (zipPath is null)
            {
                var dir = (_modDir.Text ?? "").Trim();
                if (dir.Length == 0 || !Directory.Exists(dir)) { SetHint(_modResult, "Pick the launcher's mods folder first (Browse…), or use Save zip as….", "warn"); return; }
                _api.SetModsDir(dir);
                zipPath = Path.Combine(dir, ModExport.FileStem(name) + "_mod.zip");
            }
            _api.SetModDetails(new JsonObject { ["name"] = name, ["author"] = _modAuthor.Text ?? "", ["version"] = _modVersion.Text ?? "1.0", ["description"] = _modDesc.Text ?? "" });
            bool existed = File.Exists(zipPath);
            var textures = new Dictionary<string, byte[]>(_slotCustom);
            var meshes = CollectMeshExports();
            var sounds = CollectSoundExports();
            SetHint(_modResult, "Exporting…", "");
            // the ninjas' bodies (a slot reskin of one of them then goes: Hiro's only colours his ribbon, in the body's sheet; the others'
            // would paint over the body's own picture, which has the same name)
            var (bodies, bodyNote) = await CollectBodyExports();
            foreach (var b in bodies) if (HiroBody.Named(b.Who) is { } bn) textures.Remove(bn.Slot);
            // ⚠ read the boxes HERE: a control touched from the worker throws "Call from invalid thread"
            var path = zipPath;
            string ver = (_modVersion.Text ?? "1.0").Trim(), author = (_modAuthor.Text ?? "").Trim(), desc = (_modDesc.Text ?? "").Trim();
            SetHint(_modResult, "Exporting…", "");
            var (levels, project, levelNotes) = await LevelsForExport();
            // non-mirrored ninjas, by the launcher's names (not one whose body is a model of your own: it has its own picture)
            var unmirror = _unmirrored.Select(MiniNinjas.Mods.Unmirror.WhoOf).OfType<string>().Where(w => bodies.All(b => b.Who != w)).ToList();
            var what = await Task.Run(() => ModExport.Write(path, name, ver, author, desc, textures, meshes, levels, project, sounds, bodies.Count == 0 ? null : bodies, unmirror));
            if (bodyNote.Length > 0) what += " (" + bodyNote + ")";
            var kb = new FileInfo(path).Length / 1024.0;
            SetHint(_modResult, $"{(existed ? "Replaced" : "Wrote")} {Path.GetFileName(path)} ({kb:0} KB) — {what}. Enable it in the launcher's Mods tab."
                                + (levelNotes.Count > 0 ? " ⚠ Not baked (shipped as source): " + string.Join("; ", levelNotes) : ""), levelNotes.Count > 0 ? "warn" : "ok");
            Toast("Mod exported: " + Path.GetFileName(path));
        }
        catch (Exception e) { SetHint(_modResult, "Not exported: " + e.Message, "warn"); App.Log("ExportMod", e); }
    }
}
