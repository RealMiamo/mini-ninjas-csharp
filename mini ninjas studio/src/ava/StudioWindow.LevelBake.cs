using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// LEVELS IN A MOD: each project level is exported as its SOURCE (<see cref="LevelMod"/>) -- the
/// launcher builds it from the player's own game when the mod is played -- and, once baked here,
/// ALSO as the finished level, so the launcher has nothing to build.
/// </summary>
/// <remarks>
/// (the author 2026-12-06: "can we make exported mod levels keep the modstudio file then have the mod
/// launcher bake them when trying too play. mod studio can have a bake button so it stays
/// prebacked".) A bake is kept beside the studio (level bakes/) with the hash of the source it was
/// built from: it ships only while the level is unchanged, so a mod can never carry a stale build.
/// <para>BAKED BY DEFAULT (the author 2026-12-06: "keep it backed by default but on rightclick add a unbake
/// button that you can click then rebake"): Export bakes whatever is not current. A level UNBAKED
/// from its right-click menu ships as source only (the launcher builds it); Rebake undoes that. The
/// choice is the level's own (<c>ship_source_only</c>), saved with the project. The source and the
/// .mnstudio go into the mod either way.</para>
/// </remarks>
public partial class StudioWindow
{
    static string LevelTemplateDir => Path.Combine(AssetsHere, "level template");
    static string LevelBakeDir => Path.Combine(Api.AppDir, "level bakes");

    /// <summary>The game levels are built from: the INSTALL, even when the game folder setting is the launcher's ModdedGame.</summary>
    string BuildGame => LevelBuild.PristineGame(_api.GamePath());

    readonly StackPanel _modLevels = new();
    readonly TextBlock _bakeState = Hint("");
    readonly Button _bakeBtn = Sbtn("Bake levels", small: false);
    int _packTicket;

    /// <summary>One project level, ready to ship: its kit, the kit's hash, its folder code.</summary>
    sealed record LevelPack(int Index, string Name, string Stem, string Code, SortedDictionary<string, byte[]> Kit, string Hash, bool SourceOnly)
    {
        public string BakedZip => Path.Combine(LevelBakeDir, Stem + ".zip");
        string BakedInfo => Path.Combine(LevelBakeDir, Stem + ".json");
        public bool HasBake => File.Exists(BakedZip);

        /// <summary>A bake made from exactly this source, under this code.</summary>
        public bool BakeCurrent
        {
            get
            {
                try
                {
                    return File.Exists(BakedZip) && File.Exists(BakedInfo) && JsonNode.Parse(File.ReadAllText(BakedInfo)) is JsonObject o
                           && o["hash"]?.ToString() == Hash && o["code"]?.ToString() == Code;
                }
                catch { return false; }
            }
        }

        public void SaveInfo(List<string> log) => File.WriteAllText(BakedInfo, new JsonObject
        {
            ["name"] = Name, ["code"] = Code, ["hash"] = Hash, ["baked"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["made_with"] = LevelMod.MadeWith(Api.CurrentVersion),
            ["log"] = new JsonArray(log.Select(x => (JsonNode?)x).ToArray()),
        }.ToJsonString());
    }

    /// <summary>
    /// The template levels are built from: made from the game's own C02 (<see cref="LevelTemplate"/>),
    /// the same one the launcher makes. Off the UI thread (it reads C02 the first time).
    /// </summary>
    string LevelBase(string? playDir, List<string> notes)
    {
        try { return LevelTemplate.Ensure(LevelTemplateDir, BuildGame); }
        catch (Exception e)
        {
            App.Log("level template", e);
            var old = (playDir is null ? null : LevelBuild.FindBase(playDir)) ?? LevelBuild.FindBase(_api.GamePath());
            if (old is null) throw new InvalidOperationException("the level template could not be made: " + e.Message);
            notes.Add($"⚠ the level template could not be made from this game's C02 ({e.Message}) — the old {LevelBuild.BaseCode}\\{LevelBuild.BaseStem} in the game folder was used, so the launcher may build this level differently");
            return old;
        }
    }

    /// <summary>
    /// The project's levels as the build needs them: each prop's placement worked out from the mesh
    /// the editor draws (<see cref="AnnotatePlacement"/>) -- meshes not drawn yet this session are
    /// read first, so a level never opened since the studio started builds the same.
    /// </summary>
    async Task<List<JsonObject>> ReadyLevels()
    {
        StashCurrent();
        _levelView ??= BuildLevel();
        var levels = _projLevels.Select(l => (JsonObject)l.DeepClone()).ToList();
        var need = levels.SelectMany(l => (l["items"] as JsonArray ?? []).OfType<JsonObject>())
                         .Where(x => (x["breakable"]?.ToString() ?? "").Length == 0 && x["matrix"] is not JsonArray { Count: 9 })
                         .Select(x => x["entity"]?.ToString() ?? "")
                         .Where(id => id.Length > 0 && _lView.Info("entity:" + id) is null).Distinct().ToList();
        foreach (var id in need)
        {
            try { if (await Task.Run(() => _api.EnsureEntity(id))) await LoadParts(_lView, "entity:" + id, () => _api.EntityParts(id)); }
            catch (Exception e) { App.Log("ready level: " + id, e); }
        }
        foreach (var l in levels) AnnotatePlacement(l);
        return levels;
    }

    /// <summary>Every project level packed for a mod (codes stable per level name).</summary>
    async Task<List<LevelPack>> LevelPacks()
    {
        var levels = await ReadyLevels();
        var assets = AssetsHere;
        return await Task.Run(() =>
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var outp = new List<LevelPack>();
            for (int i = 0; i < levels.Count; i++)
            {
                var l = levels[i];
                var name = Str(l, "name");
                var stem = LevelBuild.FileName(name);
                var code = LevelMod.CodeFor(stem, taken);
                taken.Add(code);
                var kit = LevelMod.Kit(l, assets);
                outp.Add(new LevelPack(i, name, stem, code, kit, LevelMod.Hash(kit), SourceOnly(l)));
            }
            return outp;
        });
    }

    static bool SourceOnly(JsonObject level) => level["ship_source_only"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>The Mod Builder's Levels card.</summary>
    Control LevelsCardBody()
    {
        _bakeBtn.Click += async (_, _) => await BakeLevels(null, dialog: true);
        ToolTip.SetTip(_bakeBtn, "Bake the levels now (Export does it too, for any not baked yet)");
        return new StackPanel
        {
            Children =
            {
                _modLevels,
                WithTop(Hint("Levels ship baked — ready to play, nothing for the launcher to build. Right-click a level to unbake it: it then ships as its source only (a much smaller mod) and the launcher builds it from the player's own game the first time it is played. The Mod Studio files go in either way."), 6),
                WithTop(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _bakeBtn } }, 12),
                WithTop(_bakeState, 8),
            },
        };
    }

    async Task RefreshLevelPacks()
    {
        int t = ++_packTicket;
        _modLevels.Children.Clear();
        if (_projLevels.Count == 0)
        {
            _modLevels.Children.Add(Hint("No levels in this project — the Level Editor makes them."));
            _bakeBtn.IsEnabled = false;
            SetHint(_bakeState, "", "");
            return;
        }
        _modLevels.Children.Add(Hint("Reading the levels…"));
        try
        {
            var packs = await LevelPacks();
            if (t == _packTicket) FillLevelState(packs);
        }
        catch (Exception e)
        {
            if (t != _packTicket) return;
            _modLevels.Children.Clear();
            _modLevels.Children.Add(Hint("Could not read the levels: " + e.Message));
            App.Log("level packs", e);
        }
    }

    void FillLevelState(List<LevelPack> packs)
    {
        _modLevels.Children.Clear();
        foreach (var p in packs)
        {
            var (glyph, colour, text) = p.SourceOnly
                ? ("◇", "#9C8C74", $"{p.Name} — unbaked: ships as its source, the launcher builds it when played")
                : p.BakeCurrent
                    ? ("✓", "#4FA085", $"{p.Name} — baked, ships ready to play ({new FileInfo(p.BakedZip).Length / 1048576.0:0} MB)")
                    : p.HasBake
                        ? ("↻", "#D69A34", $"{p.Name} — changed since it was baked: baked again when you export")
                        : ("◆", "#D69A34", $"{p.Name} — not baked yet: baked when you export");
            var row = new DockPanel
            {
                Margin = new Thickness(0, 0, 0, 6), Background = Brushes.Transparent,
                Children =
                {
                    new TextBlock { Text = glyph, Width = 22, Foreground = Brush.Parse(colour) },
                    new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap },
                },
            };
            var unbake = new MenuItem { Header = "Unbake — ship as source only", IsEnabled = !p.SourceOnly };
            var rebake = new MenuItem { Header = p.SourceOnly ? "Rebake — ship it ready to play" : "Rebake now", IsEnabled = p.SourceOnly || !p.BakeCurrent };
            unbake.Click += (_, _) => SetSourceOnly(p, true);
            rebake.Click += async (_, _) => { SetSourceOnly(p, false); await BakeLevels(p.Index, dialog: false); };
            row.ContextMenu = new ContextMenu { Items = { unbake, rebake } };
            ToolTip.SetTip(row, "Right-click to unbake or rebake");
            _modLevels.Children.Add(row);
        }
        var want = packs.Where(p => !p.SourceOnly).ToList();
        _bakeBtn.IsEnabled = want.Any(p => !p.BakeCurrent);
        if (want.Count > 0 && want.All(p => p.BakeCurrent)) SetHint(_bakeState, packs.Count == want.Count ? "All levels are baked." : $"{want.Count} level(s) baked, {packs.Count - want.Count} unbaked.", "ok");
        else if (want.Count == 0) SetHint(_bakeState, "Every level is unbaked: the launcher builds them when played.", "");
        else SetHint(_bakeState, "", "");
    }

    /// <summary>Unbake / rebake a level: its own choice, saved with the project.</summary>
    void SetSourceOnly(LevelPack p, bool on)
    {
        if (p.Index < 0 || p.Index >= _projLevels.Count) return;
        StashCurrent();
        var l = _projLevels[p.Index];
        if (on) l["ship_source_only"] = true; else l.Remove("ship_source_only");
        _levelDirty = true;
        ShowLevelState();
        if (on) _ = RefreshLevelPacks();
    }

    /// <summary>Bake what is not current: one level (<paramref name="only"/>) or every level not unbaked. Returns the log and how many failed.</summary>
    async Task<(List<string> Log, int Built, int Failed)> BakeWanted(List<LevelPack> packs, int? only, Action<string> say)
    {
        var game = BuildGame;
        if (!Directory.Exists(Path.Combine(game, "Scenes", "Locations"))) throw new InvalidOperationException("set the game folder in Settings first — levels are built from it");
        var log = new List<string>();
        int built = 0, failed = 0;
        await Task.Run(() =>
        {
            Directory.CreateDirectory(LevelBakeDir);
            foreach (var p in packs)
            {
                if (only is { } o ? p.Index != o : p.SourceOnly) continue;
                if (p.BakeCurrent) { log.Add($"■ {p.Name}: already baked from this source"); continue; }
                say($"Baking {p.Name}…");
                var tmp = p.BakedZip + ".baking";
                try
                {
                    var steps = LevelMod.Bake(p.Kit, game, LevelTemplateDir, p.Code, p.Stem, tmp, s => say($"{p.Name}: {s}"));
                    File.Move(tmp, p.BakedZip, overwrite: true);
                    p.SaveInfo(steps);
                    log.Add($"■ {p.Name}  →  {p.Code}/{p.Stem}");
                    log.AddRange(steps.Select(x => "    " + x));
                    built++;
                }
                catch (Exception e)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    log.Add($"■ {p.Name}: NOT baked — {e.Message}");
                    App.Log("bake " + p.Name, e);
                    failed++;
                }
            }
        });
        return (log, built, failed);
    }

    async Task BakeLevels(int? only, bool dialog)
    {
        _bakeBtn.IsEnabled = false;
        try
        {
            SetHint(_bakeState, "Reading the levels…", "");
            var packs = await LevelPacks();
            var (log, built, failed) = await BakeWanted(packs, only, s => Dispatcher.UIThread.Post(() => SetHint(_bakeState, s, "")));
            FillLevelState(packs);
            if (failed > 0) SetHint(_bakeState, $"{failed} level(s) could not be baked — they ship as source, and the launcher will try to build them when played.", "warn");
            else if (built > 0) SetHint(_bakeState, $"Baked {built} level(s). Export the mod to ship them.", "ok");
            if (dialog || failed > 0) ShowPlayResult(failed > 0 ? "Some levels were not baked" : "Levels baked", log, null);
        }
        catch (Exception e) { SetHint(_bakeState, "Not baked: " + e.Message, "warn"); App.Log("BakeLevels", e); _bakeBtn.IsEnabled = true; }
    }

    /// <summary>
    /// The levels and the project for an export (none when the project has no levels): every level
    /// not unbaked is baked first if its bake is not current.
    /// </summary>
    async Task<(List<LevelExport> Levels, (string, byte[])? Project, List<string> Notes)> LevelsForExport()
    {
        if (_projLevels.Count == 0) return ([], null, []);
        var packs = await LevelPacks();
        var notes = new List<string>();
        if (packs.Any(p => !p.SourceOnly && !p.BakeCurrent))
        {
            var (log, _, failed) = await BakeWanted(packs, null, s => Dispatcher.UIThread.Post(() => SetHint(_modResult, s, "")));
            if (failed > 0) notes.AddRange(log.Where(l => l.Contains("NOT baked")).Select(l => l.TrimStart('■', ' ')));
        }
        var levels = packs.Select(p => new LevelExport(p.Name, p.Code, p.Stem, p.Kit, p.Hash, !p.SourceOnly && p.BakeCurrent ? p.BakedZip : null)).ToList();
        var proj = ProjectFile();
        var name = _projPath is not null ? Path.GetFileNameWithoutExtension(_projPath) : (_modName.Text ?? "project");
        if (_modView is not null) FillLevelState(packs);
        return (levels, (name, Encoding.UTF8.GetBytes(proj.ToJsonString(Indented))), notes);
    }
}
