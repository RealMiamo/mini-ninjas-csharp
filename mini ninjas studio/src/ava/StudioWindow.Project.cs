using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// THE PROJECT: a Mod Studio file (.mnstudio, the Python studio's format) is the whole mod -- its
/// levels (scenes), its reskinned texture slots, its imported models and its mod details. The Level
/// Editor lists only the open project's levels: nothing until a project is opened or a level started.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "the level editor is wrong it shouldnt include any levels unless you open up a
/// mod studio file that has them else its empty by default".) Before this, every level ever made or
/// imported sat in one shared levels folder and was always listed.
/// <para>⚠ SAVING WRITES THE PYTHON FORMAT BACK without losing what only Python knows: each scene is
/// the original scene object with its <c>placed</c> list rebuilt -- a prop that came from the file
/// keeps every field (prim, desc, host, collision…) with only its place updated; game-archive pieces,
/// which Python cannot hold, ride along in <c>doc.cs_items</c>. The first save over a file this
/// session leaves a .bak beside it.</para>
/// </remarks>
public partial class StudioWindow
{
    JsonObject? _projRoot;                     // the project file as read (or a new one)
    string? _projPath;
    readonly List<JsonObject> _projLevels = [];
    int _projCur = -1;
    readonly HashSet<string> _backedUp = [];

    string ProjTitle => _projPath is not null ? Path.GetFileNameWithoutExtension(_projPath) : _projRoot is not null ? "untitled project" : "no project";

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    void EnsureProject() => _projRoot ??= new JsonObject { ["format"] = "mn-mod-studio", ["version"] = 1 };

    // ── the level list ──────────────────────────────────────────────────────────────────────

    void RefreshLevelList()
    {
        _levelListSync = true;
        _levelList.ItemsSource = _projLevels.Select((d, i) => Str(d, "name") + (i == _projCur ? "   ·   open" : "")).ToList();
        _levelList.SelectedIndex = _projCur;
        _levelListSync = false;
        _levelHint.Text = _projRoot is null
            ? "No project open. Open a Mod Studio file (.mnstudio) to see its levels, or start a new level."
            : _projLevels.Count == 0 ? $"{ProjTitle} has no levels yet — ＋ New starts one." : $"{ProjTitle} · click a level to open it.";
    }

    async Task PickLevelFromList()
    {
        if (_levelListSync) return;
        int i = _levelList.SelectedIndex;
        if (i < 0 || i >= _projLevels.Count || i == _projCur) return;
        await SwitchLevel(i);
    }

    /// <summary>Keep the open level's current state in the project (before switching or saving).</summary>
    void StashCurrent()
    {
        if (_projCur < 0 || _projCur >= _projLevels.Count || _levelName is null) return;
        var old = _projLevels[_projCur];
        var d = LevelJson();
        if (old["py_scene"] is JsonNode ps) d["py_scene"] = ps.DeepClone();
        d["py_placed"] = BuildPyPlaced(out var cs);
        d["cs_items"] = cs;
        if (old["ship_source_only"] is JsonNode so) d["ship_source_only"] = so.DeepClone();      // unbaked (StudioWindow.LevelBake)
        _projLevels[_projCur] = d;
    }

    async Task SwitchLevel(int i)
    {
        try
        {
            StashCurrent();
            _projCur = i;
            _undo.Clear(); _redo.Clear();
            await LoadLevelJson(_projLevels[i]);
            ShowLevelState();
            RefreshLevelList();
            FrameScene();
        }
        catch (Exception e) { Toast("could not open that level: " + e.Message); App.Log("switch level", e); }
    }

    void CloseLevel()
    {
        _projCur = -1; _levelName = null; _level.Clear(); _sel = null; _terrain = null; _spawn = null; _multi.Clear(); _selWhole = null;
        RebuildTerrain();
        _undo.Clear(); _redo.Clear();
        RefreshTree(); Redraw(); ShowProps(); ShowLevelState(); RefreshLevelList();
    }

    void NewLevel(string name)
    {
        EnsureProject();
        StashCurrent();
        _projLevels.Add(new JsonObject { ["format"] = 2, ["name"] = name, ["items"] = new JsonArray() });
        _projCur = _projLevels.Count - 1;
        _levelName = name; _level.Clear(); _sel = null; _multi.Clear(); _selWhole = null;
        // a new level starts on the Python editor's template ground: its terrain and its player start
        (_terrain, _spawn) = DefaultGround();
        RebuildTerrain();
        _undo.Clear(); _redo.Clear(); _levelDirty = true;
        RefreshTree(); Redraw(); ShowProps(); ShowLevelState(); RefreshLevelList(); FrameScene();
    }

    bool LevelNameTaken(string n) => _projLevels.Where((_, i) => i != _projCur).Any(d => string.Equals(Str(d, "name"), n, StringComparison.OrdinalIgnoreCase));

    // ── opening ─────────────────────────────────────────────────────────────────────────────

    async Task OpenProjectDialog()
    {
        try
        {
            if (!await AskSaveFirst()) return;
            var start = Str(Call(_api.py_studio()), "projects") is { Length: > 0 } pd ? pd : null;
            var opts = new FilePickerOpenOptions
            {
                Title = "Open a Mod Studio project", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Mod Studio project") { Patterns = ["*.mnstudio"] }, new FilePickerFileType("Old C# level") { Patterns = ["*.level.json"] }],
            };
            if (start is not null) opts.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(start);
            var files = await StorageProvider.OpenFilePickerAsync(opts);
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            if (path.EndsWith(".level.json", StringComparison.OrdinalIgnoreCase)) await AddOldLevel(path);
            else await OpenProject(path);
        }
        catch (Exception e) { Toast("could not open it: " + e.Message); App.Log("open project", e); }
    }

    /// <summary>Open a .mnstudio: its scenes become the levels, its reskins, models and mod details come back.</summary>
    internal async Task<bool> OpenProject(string path)
    {
        JsonObject root;
        try
        {
            if (JsonNode.Parse(PyStudio.JsonText(path)) is not JsonObject o) { Toast("that file is not a Mod Studio project"); return false; }
            if (o["format"]?.ToString() is { } f && f != "mn-mod-studio") { Toast($"not a Mod Studio project (format '{f}')"); return false; }
            root = o;
        }
        catch (Exception e) { Toast("could not read it: " + e.Message); return false; }

        // ⚠ the project's levels load INTO the Level Editor: build it first, or opening a project from
        // another tab (before the Level Editor was ever shown) died on its not-yet-made controls
        // (the "can't open the test levels" NullReferenceException, 2026-12-02).
        _levelView ??= BuildLevel();
        _entityBasis = null;
        _projRoot = root; _projPath = path; _projLevels.Clear(); _projCur = -1;
        _levelName = null; _level.Clear(); _sel = null;
        var scenes = (root["scenes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (scenes.Count == 0 && root["scene"] is JsonObject one) scenes.Add(one);
        var have = (Call(_api.entities())["items"] as JsonArray ?? []).OfType<JsonObject>().Select(o => Str(o, "id")).ToHashSet();
        var inGame = _api.CatalogueRows().Select(e => e.Id).ToHashSet();       // the rest are imported from the game as the level loads
        int props = 0, missing = 0;
        foreach (var sc in scenes)
        {
            var doc = sc["doc"] as JsonObject ?? [];
            var items = new JsonArray();
            foreach (var p in doc["placed"] as JsonArray ?? [])
            {
                if (p is not JsonObject j) continue;
                // a BREAKABLE stands at its pos with a yaw (le_place_breakable), not in origin mode
                if (j["breakable"]?.ToString() is { Length: > 0 } bkey && j["pos"] is JsonArray { Count: 3 } bp)
                {
                    props++;
                    var basset = j["asset"]?.ToString() ?? "";
                    items.Add(new JsonObject
                    {
                        ["entity"] = have.Contains(basset) ? basset : null, ["label"] = j["name"]?.ToString() ?? bkey,
                        ["pos"] = new JsonArray(D(bp[0]), D(bp[1]), D(bp[2])), ["rot_y"] = Num0(j["yaw"]), ["scale"] = 1,
                        ["breakable"] = bkey, ["loot"] = j["loot"]?.DeepClone() ?? new JsonObject(), ["py"] = j.DeepClone(),
                    });
                    continue;
                }
                // an ENEMY (le_place_enemy): its kind, where he stands, which way he faces -- drawn
                // with the kind's body, built as one of the template's own samurai
                if (j["enemy"]?.ToString() is { Length: > 0 } ekind && j["pos"] is JsonArray { Count: 3 } ep)
                {
                    props++;
                    items.Add(new JsonObject
                    {
                        ["entity"] = EnemyBody(ekind), ["enemy"] = ekind, ["label"] = j["name"]?.ToString() ?? ekind,
                        ["pos"] = new JsonArray(D(ep[0]), D(ep[1]), D(ep[2])), ["rot_y"] = Num0(j["yaw"]), ["scale"] = 1,
                        ["py"] = j.DeepClone(),
                    });
                    continue;
                }
                // ⚠ ORIGIN MODE: Python draws world = M·v + origin
                var at = (j["origin"] as JsonArray is { Count: 3 } oa ? oa : j["pos"] as JsonArray) is { Count: 3 } pa ? pa : null;
                if (at is null) continue;
                props++;
                var asset = j["asset"]?.ToString() ?? "";
                if (!have.Contains(asset) && !inGame.Contains(asset)) missing++;
                items.Add(new JsonObject
                {
                    ["entity"] = asset, ["label"] = j["name"]?.ToString() ?? "prop",
                    ["pos"] = new JsonArray(D(at[0]), D(at[1]), D(at[2])),
                    ["matrix"] = j["matrix"] is JsonArray { Count: 9 } m ? m.DeepClone() : new JsonArray(1, 0, 0, 0, 1, 0, 0, 0, 1),
                    ["rot_y"] = 0, ["scale"] = 1,
                    ["py"] = j.DeepClone(),
                });
            }
            foreach (var c in doc["cs_items"] as JsonArray ?? []) if (c is JsonObject cj) items.Add(cj.DeepClone());
            _projLevels.Add(new JsonObject
            {
                ["format"] = 2, ["name"] = sc["name"]?.ToString() ?? "scene", ["items"] = items,
                ["terrain"] = doc["terrain"]?.DeepClone(), ["spawn"] = doc["spawn"]?.DeepClone(),
                ["zones"] = doc["zones"]?.DeepClone(),
                ["ship_source_only"] = doc["ship_source_only"]?.DeepClone(),
                ["py_scene"] = sc.DeepClone(),
            });
        }
        int tex = RestoreProjectTextures(root), layers = RestoreProjectLayers(root);
        int sounds = await RestoreProjectSounds(root);
        RestoreModDetails(root);
        _levelDirty = false;
        RefreshLevelList();
        if (_projLevels.Count > 0)
        {
            int active = scenes.FindIndex(s => s["active"]?.GetValue<bool>() == true);
            await SwitchLevel(active >= 0 ? active : 0);
        }
        else CloseLevel();
        ShowLevelState();
        var bits = new List<string> { $"{_projLevels.Count} level(s)" };
        if (props > 0) bits.Add($"{props} prop(s)");
        if (tex > 0) bits.Add($"{tex} reskin(s)");
        if (layers > 0) bits.Add($"{layers} model(s)");
        if (sounds > 0) bits.Add($"{sounds} new sound(s)");
        Toast($"Opened {ProjTitle}: {string.Join(", ", bits)}" + (missing > 0 ? $" — {missing} use props this game's catalogue doesn't have." : "."));
        return true;
    }

    /// <summary>
    /// A JSON number as a double, whatever it holds. ⚠ A value built in memory keeps its C# type: a
    /// JsonValue made from an int throws on GetValue&lt;double&gt; (a parsed one converts) -- an opened
    /// project's levels failed to load because their default turn and scale were written as 0 and 1.
    /// </summary>
    static double Num0(JsonNode? n, double fallback = 0) =>
        n is JsonValue v ? (v.TryGetValue<double>(out var d) ? d : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<float>(out var f) ? f : fallback) : fallback;

    static double D(JsonNode? n) => Math.Round(Num0(n), 2);

    /// <summary>A level saved by an earlier C# studio (levels/*.level.json): added to the open project.</summary>
    async Task AddOldLevel(string path)
    {
        if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) { Toast("that file is not a level"); return; }
        EnsureProject();
        var name = Str(o, "name"); if (name.Length == 0) name = Path.GetFileName(path)[..^".level.json".Length];
        var n = name; for (int k = 2; _projLevels.Any(d => Str(d, "name") == n); k++) n = $"{name}-{k}";
        o["name"] = n;
        o.Remove("from");
        StashCurrent();
        _projLevels.Add(o);
        _levelDirty = true;
        await SwitchLevel(_projLevels.Count - 1);
        Toast($"Added '{n}' to {ProjTitle} — Save to keep it in the project.");
    }

    int RestoreProjectTextures(JsonObject root)
    {
        RestoreUnmirrored((UnmirrorOffered ? root["unmirror"] as JsonArray ?? [] : []).Select(x => x?.ToString() ?? "").Where(s => MiniNinjas.Mods.Unmirror.WhoOf(s) is not null));
        _slotCustom.Clear(); _slotCustomRgba.Clear(); _setAside.Clear();
        int n = 0;
        if (root["textures"] is not JsonObject tex) return 0;
        foreach (var (slot, node) in tex)
        {
            if (node is not JsonObject t || (int)Num0(t["active"]) is var act && act < 1) continue;
            if ((t["variants"] as JsonArray)?.ElementAtOrDefault(act - 1) is not JsonObject v || UriBytes(v["uri"]?.ToString()) is not { } bytes) continue;
            try { if (ApplySlotTexture(slot, bytes)) n++; } catch { }
        }
        return n;
    }

    int RestoreProjectLayers(JsonObject root)
    {
        _mLayers.Clear(); _selLayer = null; _baseShown.Clear();
        foreach (var node in root["layers"] as JsonArray ?? [])
        {
            if (node is not JsonObject j || j["geo"] is not JsonObject g) continue;
            var pos = new List<float>();
            foreach (var v in g["verts"] as JsonArray ?? []) if (v is JsonArray a && a.Count >= 3) { pos.Add(F(a[0])); pos.Add(F(a[1])); pos.Add(F(a[2])); }
            var idx = (g["tris"] as JsonArray ?? []).Select(x => x is JsonValue xv && xv.TryGetValue<int>(out var i) ? i : 0).ToArray();
            float[]? uv = null;
            if (g["uvs"] is JsonArray ua) { var l = new List<float>(); foreach (var u in ua) if (u is JsonArray b && b.Count >= 2) { l.Add(F(b[0])); l.Add(F(b[1])); } uv = l.Count == pos.Count / 3 * 2 ? [.. l] : null; }
            if (pos.Count < 9 || idx.Length < 3) continue;
            var x = j["xform"] as JsonObject ?? [];
            static Vector3 V3(JsonNode? n) => n is JsonArray a && a.Count >= 3 ? new Vector3(F(a[0]), F(a[1]), F(a[2])) : Vector3.Zero;
            var l2 = new Layer
            {
                Id = "L" + (++_layerSeq), Name = j["name"]?.ToString() ?? "model", Target = j["target"]?.ToString() ?? "sword",
                Pos = [.. pos], Idx = idx, Uv = uv, TexPng = UriBytes(j["tex"]?.ToString()),
                Off = V3(x["off"]), Rot = V3(x["rot"]), Pivot = V3(x["pivot"]), Scale = x["scale"] is JsonValue sv && sv.TryGetValue<double>(out var s) ? (float)s : 1f,
                Visible = j["visible"]?.GetValue<bool>() != false,
                KeepPack = j["keep_pack"]?.GetValue<bool>() != false, Ribbon = j["ribbon"]?.GetValue<bool>() == true,
            };
            // its own bones (an FBX made on his skeleton): four a point
            if (j["skin"] is JsonObject sk && sk["bones"] is JsonArray sb && sk["weights"] is JsonArray sw && sb.Count == pos.Count / 3 * 4 && sw.Count == sb.Count)
            {
                l2.Bones = [.. sb.Select(x => x is JsonValue xv && xv.TryGetValue<int>(out var i) ? i : 0)];
                l2.Weights = [.. sw.Select(F)];
            }
            // where its own skeleton has his bones (null: none there); which skeleton it moves with (older projects: its own weights or his)
            if (j["joints"] is JsonArray ja && ja.Count > 0 && ja.Count % 3 == 0)
                l2.Joints = [.. ja.Select(x => x is JsonValue xv && xv.TryGetValue<double>(out var d) ? (float)d : float.NaN)];
            l2.Rig = j["rig"]?.ToString() is "hiro" or "own" or "auto" ? j["rig"]!.ToString() : l2.Bones is not null ? "own" : "hiro";
            if (l2.Rig == "own" && l2.Bones is null) l2.Rig = "hiro";
            _mLayers.Add(l2);
            UploadLayer(l2);
        }
        if (_target is not null) { ShowTargetScene(); RefreshTargetPanel(); }
        return _mLayers.Count;
    }

    static float F(JsonNode? n) => (float)Num0(n);

    void RestoreModDetails(JsonObject root)
    {
        if (root["mod"] is not JsonObject m) return;
        var o = new JsonObject
        {
            ["name"] = m["name"]?.ToString() is { Length: > 0 } nm && nm != "untitled" ? nm : ProjTitle.Replace(' ', '_'),
            ["author"] = m["author"]?.ToString() ?? "", ["version"] = m["version"]?.ToString() ?? "1.0", ["description"] = m["description"]?.ToString() ?? "",
        };
        _api.SetModDetails(o);
        if (_modView is not null)
        {
            _modName.Text = o["name"]!.ToString(); _modAuthor.Text = o["author"]!.ToString();
            _modVersion.Text = o["version"]!.ToString(); _modDesc.Text = o["description"]!.ToString();
        }
    }

    static byte[]? UriBytes(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        int c = uri.IndexOf(',');
        try { return Convert.FromBase64String(c >= 0 ? uri[(c + 1)..] : uri); } catch { return null; }
    }

    // ── saving ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The open level's props in Python's form (origin mode), and the pieces Python cannot hold.</summary>
    JsonArray BuildPyPlaced(out JsonArray csItems)
    {
        var placed = new JsonArray();
        csItems = [];
        var all = LevelJson()["items"] as JsonArray ?? [];
        for (int i = 0; i < _level.Count; i++)
        {
            var it = _level[i];
            if (it.Breakable.Length > 0)
            {
                // le_place_breakable's record: kind, where it stands, which way it faces, what it drops
                var brkE = it.Py?.DeepClone() as JsonObject ?? new JsonObject
                {
                    ["id"] = "b" + (1 + placed.OfType<JsonObject>().Select(x => x["id"]?.ToString() ?? "").Where(x => x.StartsWith('b') && int.TryParse(x[1..], out _)).Select(x => int.Parse(x[1..])).DefaultIfEmpty(0).Max()),
                };
                brkE["breakable"] = it.Breakable;
                brkE["asset"] = it.Entity.Length > 0 ? it.Entity : (KindOf(it.Breakable)?.Asset ?? "breakable:" + it.Breakable);
                brkE["name"] = it.P.Label;
                brkE["loot"] = new JsonObject(it.Loot.Where(kv => kv.Value > 0).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)));
                brkE["pos"] = new JsonArray(R2(it.P.Pos.X), R2(it.P.Pos.Y), R2(it.P.Pos.Z));
                brkE["yaw"] = Math.Round(it.P.RotY, 1);
                brkE["matrix"] = new JsonArray(1, 0, 0, 0, 1, 0, 0, 0, 1);
                if (_lView.Info(it.P.Key) is { } bi)
                {
                    var (mn, mx) = it.P.WorldBox(bi);
                    brkE["box"] = new JsonObject { ["min"] = new JsonArray(R2(mn.X), R2(mn.Y), R2(mn.Z)), ["max"] = new JsonArray(R2(mx.X), R2(mx.Y), R2(mx.Z)) };
                    brkE["origin"] = new JsonArray(R2(it.P.Pos.X), R2(mn.Y), R2(it.P.Pos.Z));
                }
                placed.Add(brkE);
                continue;
            }
            if (it.Enemy.Length > 0)
            {
                // le_place_enemy's record: the kind, where he stands, his yaw
                var en = it.Py?.DeepClone() as JsonObject ?? new JsonObject
                {
                    ["id"] = "e" + (1 + placed.OfType<JsonObject>().Select(x => x["id"]?.ToString() ?? "").Where(x => x.StartsWith('e') && int.TryParse(x[1..], out _)).Select(x => int.Parse(x[1..])).DefaultIfEmpty(0).Max()),
                };
                en["enemy"] = it.Enemy;
                en["asset"] = "enemy:" + it.Enemy;
                en["name"] = it.P.Label;
                en["pos"] = new JsonArray(R2(it.P.Pos.X), R2(it.P.Pos.Y), R2(it.P.Pos.Z));
                en["origin"] = new JsonArray(R2(it.P.Pos.X), R2(it.P.Pos.Y), R2(it.P.Pos.Z));
                en["yaw"] = Math.Round(it.P.RotY, 1);
                placed.Add(en);
                continue;
            }
            if (it.Entity.Length == 0) { csItems.Add(all[i]?.DeepClone()); continue; }
            var info = _lView.Info(it.P.Key);
            Matrix4x4 m;
            if (it.P.Basis is { } b) m = Matrix4x4.CreateScale(it.P.Scale) * b * Matrix4x4.CreateTranslation(it.P.Pos);
            else if (info is not null) m = it.P.Model(info);
            else { if (it.Py is { } keep) placed.Add(keep.DeepClone()); continue; }      // not shown: as it was
            var origin = m.Translation;
            var e = it.Py?.DeepClone() as JsonObject ?? new JsonObject { ["id"] = "cs" + Guid.NewGuid().ToString("N")[..10], ["asset"] = it.Entity };
            e["name"] = it.P.Label;
            var mat9 = Placed.ToColumnMajor(m);
            if (it.Py is { } raw && Vec(raw["origin"] ?? raw["pos"]) is { } oldOrigin)
            {
                // ⚠ A PROP FROM THE FILE: Python's `pos` is its placing point and `origin` where the mesh
                // is drawn from -- different points (a house's differ by ~47). Move both, and its
                // box, by exactly how far it moved; an untouched prop comes back byte-for-byte.
                var delta = origin - oldOrigin;
                bool turned = raw["matrix"] is not JsonArray { Count: 9 } om || om.Select((x, k) => Math.Abs(Num0(x) - mat9[k])).Max() > 1e-4;
                if (delta.Length() > 0.005f || turned)
                {
                    e["origin"] = new JsonArray(R2(origin.X), R2(origin.Y), R2(origin.Z));
                    if (Vec(raw["pos"]) is { } op) e["pos"] = new JsonArray(R2(op.X + delta.X), R2(op.Y + delta.Y), R2(op.Z + delta.Z));
                    if (turned) e["matrix"] = new JsonArray(mat9.Select(x => (JsonNode?)Math.Round(x, 6)).ToArray());
                    if (!turned && raw["box"] is JsonObject bx && Vec(bx["min"]) is { } bmn && Vec(bx["max"]) is { } bmx)
                    {
                        e["box"] = new JsonObject
                        {
                            ["min"] = new JsonArray(R2(bmn.X + delta.X), R2(bmn.Y + delta.Y), R2(bmn.Z + delta.Z)),
                            ["max"] = new JsonArray(R2(bmx.X + delta.X), R2(bmx.Y + delta.Y), R2(bmx.Z + delta.Z)),
                        };
                    }
                    else if (info is not null)
                    {
                        var (mn2, mx2) = it.P.WorldBox(info);
                        e["box"] = new JsonObject { ["min"] = new JsonArray(R2(mn2.X), R2(mn2.Y), R2(mn2.Z)), ["max"] = new JsonArray(R2(mx2.X), R2(mx2.Y), R2(mx2.Z)) };
                    }
                }
                placed.Add(e);
                continue;
            }
            e["pos"] = new JsonArray(R2(origin.X), R2(origin.Y), R2(origin.Z));
            e["origin"] = new JsonArray(R2(origin.X), R2(origin.Y), R2(origin.Z));
            e["matrix"] = new JsonArray(mat9.Select(x => (JsonNode?)Math.Round(x, 6)).ToArray());
            if (info is not null)
            {
                var (mn, mx) = it.P.WorldBox(info);
                e["box"] = new JsonObject { ["min"] = new JsonArray(R2(mn.X), R2(mn.Y), R2(mn.Z)), ["max"] = new JsonArray(R2(mx.X), R2(mx.Y), R2(mx.Z)) };
                if (e["size"] is null) { var s = mx - mn; e["size"] = new JsonArray(R2(s.X), R2(s.Y), R2(s.Z)); }
            }
            placed.Add(e);
        }
        return placed;
    }

    static double R2(float v) => Math.Round(v, 2);

    static Vector3? Vec(JsonNode? n) => n is JsonArray { Count: >= 3 } a ? new Vector3((float)Num0(a[0]), (float)Num0(a[1]), (float)Num0(a[2])) : null;

    /// <summary>A level as a Python scene: its original scene object, the props rebuilt, the rest kept.</summary>
    static JsonObject ToPyScene(JsonObject level, bool active)
    {
        var sc = level["py_scene"]?.DeepClone() as JsonObject ?? new JsonObject { ["code"] = "S12" };
        sc["name"] = Str(level, "name");
        sc["active"] = active;
        var doc = sc["doc"] as JsonObject ?? new JsonObject { ["placed"] = new JsonArray(), ["textures"] = new JsonArray() };
        sc["doc"] = doc;
        doc["terrain"] = level["terrain"]?.DeepClone();
        doc["spawn"] = level["spawn"]?.DeepClone();
        if (level["zones"] is JsonArray zs) doc["zones"] = zs.DeepClone();
        if (level["py_placed"] is JsonArray pp) doc["placed"] = pp.DeepClone();               // edited this session
        if (level["cs_items"] is JsonArray cs) { if (cs.Count > 0) doc["cs_items"] = cs.DeepClone(); else doc.Remove("cs_items"); }
        if (SourceOnly(level)) doc["ship_source_only"] = true; else doc.Remove("ship_source_only");
        doc["placed"] ??= new JsonArray();
        return sc;
    }

    async Task SaveProject(bool saveAs = false)
    {
        try
        {
            EnsureProject();
            StashCurrent();
            var path = _projPath;
            if (path is null || saveAs)
            {
                var start = Str(Call(_api.py_studio()), "projects") is { Length: > 0 } pd ? pd : null;
                var opts = new FilePickerSaveOptions
                {
                    Title = "Save the Mod Studio project", SuggestedFileName = (_projPath is null ? "my_mod" : Path.GetFileNameWithoutExtension(_projPath)) + ".mnstudio",
                    DefaultExtension = "mnstudio", FileTypeChoices = [new FilePickerFileType("Mod Studio project") { Patterns = ["*.mnstudio"] }],
                };
                if (start is not null) opts.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(start);
                var f = await StorageProvider.SaveFilePickerAsync(opts);
                if (f?.TryGetLocalPath() is not { } p) return;
                path = p;
            }
            var root = ProjectFile();
            var text = await Task.Run(() => root.ToJsonString(Indented));
            // ⚠ the first save over a file this session keeps the file as it was beside it
            if (File.Exists(path) && _backedUp.Add(Path.GetFullPath(path))) File.Copy(path, path + ".bak", overwrite: true);
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, text);
            File.Move(tmp, path, overwrite: true);
            _projRoot = root; _projPath = path; _levelDirty = false;
            ShowLevelState(); RefreshLevelList();
            AudioHeader();
            Toast($"Saved {Path.GetFileName(path)} — {_projLevels.Count} level(s), {_slotCustom.Count} reskin(s), {_mLayers.Count} model(s)" + (_newSounds.Count > 0 ? $", {_newSounds.Count} new sound(s)." : "."));
        }
        catch (Exception e) { Toast("could not save: " + e.Message); App.Log("save project", e); }
    }

    /// <summary>The project as a .mnstudio file (the Python format): what Save writes, and what an exported mod carries.</summary>
    JsonObject ProjectFile()
    {
        EnsureProject();
        StashCurrent();
        var root = (JsonObject)_projRoot!.DeepClone();
        root["format"] = "mn-mod-studio";
        root["version"] ??= 1;
        root["savedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var scenes = new JsonArray(_projLevels.Select((l, i) => (JsonNode?)ToPyScene(l, i == _projCur)).ToArray());
        root["scenes"] = scenes;
        root["scene"] = scenes.Count > 0 ? (_projCur >= 0 ? scenes[_projCur] : scenes[0])!.DeepClone() : null;
        root["textures"] = ProjectTextures(root["textures"] as JsonObject);
        root["layers"] = ProjectLayers();
        // the body slots drawn non-mirrored (their reskins, above, are sheets)
        if (_unmirrored.Count > 0) root["unmirror"] = new JsonArray([.. _unmirrored.Order(StringComparer.Ordinal).Select(s => (JsonNode?)s)]); else root.Remove("unmirror");
        // the new sounds (the Audio tab): the files they were made from, to be made again when it is opened
        if (_newSounds.Count > 0) root["sounds"] = ProjectSounds(); else root.Remove("sounds");
        var d = _api.ModDetails();
        if (_modView is not null) d = new JsonObject { ["name"] = _modName.Text ?? "", ["author"] = _modAuthor.Text ?? "", ["version"] = _modVersion.Text ?? "1.0", ["description"] = _modDesc.Text ?? "" };
        var mod = root["mod"] as JsonObject ?? new JsonObject { ["scope"] = "__all" };
        foreach (var k in new[] { "name", "author", "version", "description" }) if (d[k] is { } v) mod[k] = v.DeepClone();
        root["mod"] = mod;
        if (d["name"] is { } mn) root["modName"] = mn.DeepClone();
        return root;
    }

    /// <summary>Python's texture block: every slot's variants kept, ours added and made active.</summary>
    JsonObject ProjectTextures(JsonObject? old)
    {
        var o = old?.DeepClone() as JsonObject ?? [];
        foreach (var (slot, node) in o.ToList()) if (node is JsonObject t) t["active"] = 0;
        foreach (var (slot, png) in _slotCustom)
        {
            var uri = "data:image/png;base64," + Convert.ToBase64String(png);
            var t = o[slot] as JsonObject ?? new JsonObject { ["variants"] = new JsonArray() };
            var vs = t["variants"] as JsonArray ?? [];
            int at = vs.OfType<JsonObject>().ToList().FindIndex(v => UriBytes(v["uri"]?.ToString()) is { } b && b.AsSpan().SequenceEqual(png));
            if (at < 0) { vs.Add(new JsonObject { ["name"] = slot + "_custom", ["uri"] = uri }); at = vs.Count - 1; }
            t["variants"] = vs; t["active"] = at + 1;
            o[slot] = t;
        }
        return o;
    }

    JsonArray ProjectLayers()
    {
        static JsonArray V(Vector3 v) => new(Math.Round(v.X, 4), Math.Round(v.Y, 4), Math.Round(v.Z, 4));
        var arr = new JsonArray();
        foreach (var l in _mLayers)
        {
            var verts = new JsonArray();
            for (int i = 0; i + 2 < l.Pos.Length; i += 3) verts.Add(new JsonArray(Math.Round(l.Pos[i], 4), Math.Round(l.Pos[i + 1], 4), Math.Round(l.Pos[i + 2], 4)));
            JsonArray? uvs = null;
            if (l.Uv is { } uv) { uvs = []; for (int i = 0; i + 1 < uv.Length; i += 2) uvs.Add(new JsonArray(Math.Round(uv[i], 5), Math.Round(uv[i + 1], 5))); }
            arr.Add(new JsonObject
            {
                ["name"] = l.Name, ["target"] = l.Target, ["visible"] = l.Visible, ["opacity"] = 0.85, ["color"] = "--accent",
                ["xform"] = new JsonObject { ["scale"] = l.Scale, ["off"] = V(l.Off), ["rot"] = V(l.Rot), ["baseScale"] = l.Scale, ["pivot"] = V(l.Pivot) },
                ["geo"] = new JsonObject { ["verts"] = verts, ["uvs"] = uvs, ["tris"] = new JsonArray(l.Idx.Select(x => (JsonNode?)x).ToArray()) },
                ["tex"] = l.TexPng is { } p ? "data:image/png;base64," + Convert.ToBase64String(p) : null,
                ["keep_pack"] = l.KeepPack, ["ribbon"] = l.Ribbon, ["rig"] = l.Rig,
                ["joints"] = l.Joints is { } jt ? new JsonArray(jt.Select(x => float.IsNaN(x) ? null : (JsonNode?)Math.Round(x, 4)).ToArray()) : null,
                ["skin"] = l.Bones is { } b && l.Weights is { } w ? new JsonObject
                {
                    ["bones"] = new JsonArray(b.Select(x => (JsonNode?)x).ToArray()),
                    ["weights"] = new JsonArray(w.Select(x => (JsonNode?)Math.Round(x, 4)).ToArray()),
                } : null,
            });
        }
        return arr;
    }

    /// <summary>Unsaved project work before opening another (or starting a new one): Save / Don't save / Cancel.</summary>
    /// <summary>Work that isn't saved (work done with no project file yet counts too: a model imported, a reskin, a new sound).</summary>
    bool Unsaved() => _levelDirty && !(_projRoot is null && _mLayers.Count == 0 && _slotCustom.Count == 0 && _newSounds.Count == 0);

    async Task<bool> AskSaveFirst()
    {
        if (!Unsaved()) return true;
        var tcs = new TaskCompletionSource<int>();
        var save = new Button { Content = "Save" }; save.Classes.Add("primary");
        var drop = new Button { Content = "Don't save" }; drop.Classes.Add("sbtn");
        var cancel = new Button { Content = "Cancel" }; cancel.Classes.Add("sbtn");
        save.Click += (_, _) => tcs.TrySetResult(1); drop.Click += (_, _) => tcs.TrySetResult(0); cancel.Click += (_, _) => tcs.TrySetResult(-1);
        ShowDialog(SmallDialog("Unsaved changes", Hint((_projPath is not null ? ProjTitle : "This project") + " has changes that are not saved. Save them first?"), Buttons(cancel, drop, save)));
        int r = await tcs.Task;
        CloseDialog();
        if (r < 0) return false;
        if (r == 1) { await SaveProject(); if (_levelDirty) return false; }
        return true;
    }

    bool _closeAsking;

    /// <summary>
    /// Closing the studio asks to save first (the author 2026-12-22: "also ask save changes when closing the studio"): the title
    /// bar's X, Alt+F4, the taskbar's Close. A close from the code itself (the tests' own) doesn't ask; Restart after an
    /// update asks through CloseAsking.
    /// </summary>
    void AskOnClose()
    {
        Closing += (_, e) =>
        {
            if (e.IsProgrammatic || !Unsaved()) return;
            e.Cancel = true;
            Dispatcher.UIThread.Post(() => _ = CloseAsking());
        };
    }

    /// <summary>Close the studio once the unsaved work is saved or let go (Cancel keeps it open).</summary>
    internal async Task<bool> CloseAsking()
    {
        if (_closeAsking) return false;
        _closeAsking = true;
        try { if (!await AskSaveFirst()) return false; }
        catch (Exception e) { App.Log("close", e); return false; }
        finally { _closeAsking = false; }
        Close();
        return true;
    }

    /// <summary>New / Open / Save project buttons for a mode's action bar.</summary>
    void ProjectActions()
    {
        var neu = Tb("📄  New", () => _ = NewProject()); ToolTip.SetTip(neu, "Start a new, empty project (asks to save the changes first)");
        var open = Tb("📂  Open", () => _ = OpenProjectDialog()); ToolTip.SetTip(open, "Open a Mod Studio project (.mnstudio)");
        var save = Tb("💾  Save", () => _ = SaveProject()); ToolTip.SetTip(save, "Save the project (Ctrl+S)");
        _actions.Children.Add(neu);
        _actions.Children.Add(open);
        _actions.Children.Add(save);
    }

    /// <summary>
    /// A new, empty project (the author 2026-12-22: "a new file button besides save. then ask save changes if there is something
    /// unsaved"): its levels, reskins, models and new sounds all gone, the mod's name and description cleared (the author stays).
    /// </summary>
    internal async Task NewProject()
    {
        try
        {
            if (!await AskSaveFirst()) return;
            var empty = new JsonObject { ["format"] = "mn-mod-studio", ["version"] = 1 };
            _levelView ??= BuildLevel();
            _entityBasis = null;
            _projLevels.Clear();
            CloseLevel();
            // the reskins off the views: back to the game's pictures
            foreach (var slot in _slotCustom.Keys.ToList())
            {
                var orig = DecodePng(_slotOriginal.GetValueOrDefault(slot));
                _mView.SetGroupTexture("target:", slot, orig?.Rgba, orig?.W ?? 0, orig?.H ?? 0);
            }
            RestoreProjectTextures(empty);
            RestoreProjectLayers(empty);
            await RestoreProjectSounds(empty);
            _projRoot = empty; _projPath = null;
            var author = _api.ModDetails()["author"]?.ToString() ?? "";
            RestoreModDetails(new JsonObject { ["mod"] = new JsonObject { ["name"] = "my_mod", ["author"] = author, ["version"] = "1.0", ["description"] = "" } });
            _levelDirty = false;
            ShowTargetScene(); RefreshTargetPanel();
            ShowLevelState(); RefreshLevelList(); AudioHeader();
            if (_modView is not null) FillModSummary();
            Toast("New project — empty. Save gives it a name.");
        }
        catch (Exception e) { Toast("could not start a new project: " + e.Message); App.Log("new project", e); }
    }
}
