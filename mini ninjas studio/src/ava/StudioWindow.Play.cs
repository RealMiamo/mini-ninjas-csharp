using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// ▶ BUILD &amp; PLAY: every level of the project built into the game (see <see cref="LevelBuild"/>),
/// then the game started with its console, where <c>load &lt;name&gt;</c> opens any of them.
/// </summary>
/// <remarks>
/// (the author 2026-11-30.) As the Python studio's le_play: all levels go in, not just the open one, so
/// several can be tried in one session. ⚠ Unlike it, a running game is NEVER closed for you (no
/// blanket taskkill): you are asked to close it. What was put into the game is recorded in
/// staged_levels.json beside the studio and taken out again at the next build, so levels removed
/// from the project do not linger, and each keeps its folder code between builds.
/// <para>
/// ⚠ AND THEY ARE IN THE GAME FOR THAT LAUNCH ONLY (the author 2026-12-08: "the mod studio build and play
/// levels are only supposed too show in the game when u click on build and play for them"). The game
/// folder gets its own record (PlayStage) that the launcher's Launch clears, and the menu's Custom
/// levels page lists them only when Build &amp; Play wrote it (PlayMenu).
/// </para>
/// </remarks>
public partial class StudioWindow
{
    // ⚠ a TEST build keeps its own record: sharing it let a test remove the level the author had built (2026-11-30)
    static string StagedPath => Path.Combine(Api.AppDir, Program.Has("--build-test") ? "staged_levels.test.json" : "staged_levels.json");

    async Task BuildAndPlay()
    {
        try
        {
            if (_projLevels.Count == 0 || _levelName is null && _projLevels.Count == 0) { Toast("No levels to play — make one first (✦ New level)."); return; }
            StashCurrent();
            var playDir = LevelBuild.PlayDir(Api.AppDir, _api.GamePath());
            if (playDir is null) { ShowPlayResult("Can't start the game", ["No game found. Set the game folder in Settings, or keep the C# launcher (with its ModdedGame copy) beside this studio."], null); return; }
            var tools = LevelBuild.LauncherTools(Api.AppDir);
            if (tools is null) { ShowPlayResult("Can't start the game", ["The launcher's tools (tools\\mninject.exe and tools\\MiniNinjasOverlay.dll) were not found — they put the console into the game."], null); return; }
            if (LevelBuild.GameRunning(playDir)) { ShowPlayResult("Close the game first", ["Mini Ninjas is running. Close it, then press ▶ Build & Play again — the levels are replaced in its folder, and a running game keeps the old ones."], null); return; }

            Status(viewer: "building…");
            Toast($"Building {_projLevels.Count} level(s)…");
            var staged = LoadStaged();
            var log = new List<string>();
            // the levels and the template exactly as an exported mod's levels are built (StudioWindow.LevelBake)
            var levels = await ReadyLevels();
            var shipped = PlaceAsset.ShippedLevels(BuildGame, _api.GamePath(), playDir);
            var assetsDir = Path.Combine(Api.AppDir, "game assets");
            var names = new List<string>();
            var built = new List<PlayStage.Level>();
            string menu = "";
            await Task.Run(() =>
            {
                var baseZip = LevelBase(playDir, log);
                int spawnIdx = LevelBuild.TemplateSpawnIdx(baseZip);
                // the last build's files out first: removed or renamed levels must not linger
                foreach (var f in staged.Files) try { if (File.Exists(f)) File.Delete(f); } catch { }
                foreach (var d in staged.Dirs) try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
                var files = new List<string>(); var dirs = new List<string>(); var codes = new Dictionary<string, string>();
                foreach (var lv in levels)
                {
                    string level = Str(lv, "name");
                    try
                    {
                        var stem = LevelBuild.FileName(level);
                        var code = LevelBuild.CodeFor(playDir, stem, staged.Codes.Where(kv => !codes.ContainsValue(kv.Value)).ToDictionary());
                        codes[stem] = code;
                        var dir = Path.Combine(playDir, "Scenes", "Locations", code);
                        if (!Directory.Exists(dir)) dirs.Add(dir);
                        var outZip = Path.Combine(dir, stem + ".zip");
                        var steps = LevelBuild.Build(baseZip, outZip, code, stem, lv, spawnIdx, assetsDir, shipped);
                        LevelBuild.LinkSounds(baseZip, outZip);
                        files.Add(outZip); files.Add(Path.ChangeExtension(outZip, ".WAV")); files.Add(Path.ChangeExtension(outZip, ".WHD"));
                        steps.AddRange(NotBuiltYet(lv));
                        log.Add($"■ {level}  →  load {stem}");
                        log.AddRange(steps.Select(x => "    " + x));
                        names.Add(stem);
                        built.Add(new PlayStage.Level(code, stem));
                    }
                    catch (Exception e) { log.Add($"■ {level}: NOT built — {e.Message}"); }
                }
                SaveStaged(new Staged(files, dirs, codes));
                // ⚠ in the game for THIS launch only: the launcher's next Launch takes them out (PlayStage)
                try { PlayStage.Add(playDir, files, built); }
                catch (Exception e) { log.Add($"⚠ the game folder's Build & Play record could not be written ({e.Message}) — the launcher will not know to take these levels out"); }
                try { menu = PlayMenu(playDir, built); }
                catch (Exception e) { log.Add($"⚠ the game menu was not changed ({e.Message}) — use the console's load"); App.Log("play menu", e); }
            });
            Status(viewer: "ready");
            if (names.Count == 0) { ShowPlayResult("Nothing was built", log, null); return; }
            _playMenu = menu == "on";
            if (Program.Has("--no-start")) { ShowPlayResult("Built (not started: --no-start)", log, names); return; }
            LevelBuild.StartGame(playDir, tools);
            ShowPlayResult("The game is starting", log, names);
        }
        catch (Exception e) { Status(viewer: "ready"); ShowPlayResult("Build & Play failed", [e.Message], null); App.Log("BuildAndPlay", e); }
    }

    /// <summary>Whether the last Build &amp; Play put its levels on the game menu's Custom levels page.</summary>
    bool _playMenu;

    /// <summary>
    /// The game menu's Custom levels page for this launch: the levels just built on a page of their
    /// own, with the enabled mods' pages as the launcher makes them. "on" if the page has them, "" if
    /// the menu was left alone.
    /// </summary>
    /// <remarks>
    /// ⚠ ONLY IN THE LAUNCHER'S GAME COPY (ModdedGame). The launcher rebuilds that menu at every Launch,
    /// without these levels; the player's own installation is never patched from here.
    /// The launcher's own switches decide the buttons, so a menu the author turned off stays off.
    /// </remarks>
    static string PlayMenu(string playDir, List<PlayStage.Level> built)
    {
        if (built.Count == 0 || ModExport.FindLauncherMods(Api.AppDir) is not { } mods) return "";
        var home = Path.GetDirectoryName(mods)!;
        if (!string.Equals(Path.GetFullPath(Path.Combine(home, "ModdedGame")).TrimEnd('\\'), Path.GetFullPath(playDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return "";
        var cfgPath = Path.Combine(home, "config.json");
        if (!File.Exists(cfgPath) || JsonNode.Parse(File.ReadAllText(cfgPath)) is not JsonObject cfg) return "";
        var on = (cfg["enabled_mods"] as JsonArray ?? []).Select(m => Path.Combine(mods, m?.ToString() ?? "")).Where(File.Exists).ToList();
        var sh = cfg["shader"] as JsonObject;
        bool Switch(string k) => sh?[k] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
        if (!Switch("enable_custom_levels_menu")) return "";
        var note = MiniNinjas.Launcher.CustomLevelsMenu.Apply(playDir, true, on, Switch("enable_servers_menu"),
            [.. built.Select(l => new MiniNinjas.Launcher.CustomLevelsMenu.Level(l.Code, l.Name))]);
        if (note.StartsWith("custom levels menu:", StringComparison.Ordinal) || note.StartsWith("the game menu", StringComparison.Ordinal))
            throw new InvalidOperationException(note);
        return "on";
    }

    /// <summary>What the level has that this builder does not put in yet -- said out loud, not skipped silently.</summary>
    static IEnumerable<string> NotBuiltYet(JsonObject lv)
    {
        // what is still not built: pieces taken straight from a game ARCHIVE (not a library prop)
        int n = (lv["items"] as JsonArray)?.OfType<JsonObject>().Count(x => (x["breakable"]?.ToString() ?? "").Length == 0 && (x["entity"]?.ToString() ?? "").Length == 0) ?? 0;
        if (n > 0) yield return $"⚠ {n} piece(s) from the game archives are not built in (only library props and breakables are) — use Named props";
        var t = lv["terrain"] as JsonObject;
        int water = (t?["water"] as JsonArray)?.OfType<JsonObject>().Count(w => (w["points"] as JsonArray)?.Count >= 3) ?? 0;
        if (water > 0) yield return $"⚠ {water} pool(s) of water: drawn in the editor, not built into the game yet";
        int zones = (lv["zones"] as JsonArray)?.OfType<JsonObject>().Count(z => (z["points"] as JsonArray)?.Count > 0) ?? 0;
        if (zones > 0) yield return $"⚠ {zones} trigger zone(s): drawn in the editor, not built into the game yet";
    }

    /// <summary>
    /// Each prop's placement as the build needs it, from exactly what the editor draws: "bw" its world
    /// orientation (row-major 3x3, world = M·v; scale left out -- the game's collision does not scale)
    /// and "bs" where its local origin stands.
    /// </summary>
    void AnnotatePlacement(JsonObject level)
    {
        foreach (var x in (level["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = x["entity"]?.ToString() ?? "";
            if (id.Length == 0 || (x["breakable"]?.ToString() ?? "").Length > 0 || x["pos"] is not JsonArray { Count: 3 } pa) continue;
            var pl = new Placed { Pos = new System.Numerics.Vector3((float)Num0(pa[0]), (float)Num0(pa[1]), (float)Num0(pa[2])), RotY = (float)Num0(x["rot_y"]), Scale = 1f };
            SceneView.MeshInfo? info = null;
            if (x["matrix"] is JsonArray { Count: 9 } m) pl.Basis = Placed.FromColumnMajor([.. m.Select(v => (float)Num0(v))]);
            else
            {
                pl.AssetBasis = EntityBasis(id);
                info = _lView.Info("entity:" + id);
                if (info is null) continue;                  // never drawn: placement unknown, the build says so
            }
            var model = pl.Model(info ?? new SceneView.MeshInfo());
            x["bw"] = new JsonArray(Placed.ToColumnMajor(model).Select(v => (JsonNode?)Math.Round(v, 6)).ToArray());
            x["bs"] = new JsonArray(Math.Round(model.M41, 2), Math.Round(model.M42, 2), Math.Round(model.M43, 2));
        }
    }

    void ShowPlayResult(string title, List<string> log, List<string>? names)
    {
        var body = new StackPanel { Spacing = 2 };
        if (names is { Count: > 0 })
        {
            if (_playMenu)
                body.Children.Add(new TextBlock { Text = $"In the game's main menu: Custom levels → {MiniNinjas.Launcher.CustomLevelsMenu.StudioPage}. They are in the game for this launch only: the launcher's next Launch takes them out.", FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
            body.Children.Add(new TextBlock { Text = (_playMenu ? "Or, once in the game: " : "When the game is up: ") + "press C to open the console, then type", FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
            foreach (var n in names)
                body.Children.Add(new TextBlock { Text = "load " + n, FontFamily = new FontFamily("Consolas, monospace"), FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#F3A488"), Margin = new Thickness(12, 4, 0, 4) });
            body.Children.Add(WithTop(Lab("Build log"), 10));
        }
        foreach (var l in log)
            body.Children.Add(new TextBlock
            {
                Text = l, FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                Foreground = Brush.Parse(l.Contains('⚠') ? "#D69A34" : l.StartsWith('■') ? "#ECE4D5" : "#9C8C74"),
                FontWeight = l.StartsWith('■') ? FontWeight.SemiBold : FontWeight.Normal, Margin = new Thickness(0, l.StartsWith('■') ? 6 : 0, 0, 0),
            });
        var ok = new Button { Content = "OK" }; ok.Classes.Add("primary");
        ok.Click += (_, _) => CloseDialog();
        var box = SmallDialog(title, new ScrollViewer { Content = body, MaxHeight = 440 }, Buttons(ok));
        box.MaxWidth = 640;
        ShowDialog(box);
    }

    sealed record Staged(List<string> Files, List<string> Dirs, Dictionary<string, string> Codes);

    static Staged LoadStaged()
    {
        try
        {
            if (File.Exists(StagedPath) && JsonNode.Parse(File.ReadAllText(StagedPath)) is JsonObject o)
                return new Staged(
                    (o["files"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList(),
                    (o["dirs"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList(),
                    (o["codes"] as JsonObject ?? []).ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? ""));
        }
        catch { }
        return new Staged([], [], []);
    }

    static void SaveStaged(Staged s)
    {
        var o = new JsonObject
        {
            ["files"] = new JsonArray(s.Files.Select(f => (JsonNode?)f).ToArray()),
            ["dirs"] = new JsonArray(s.Dirs.Select(f => (JsonNode?)f).ToArray()),
            ["codes"] = new JsonObject(s.Codes.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
        };
        File.WriteAllText(StagedPath, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
