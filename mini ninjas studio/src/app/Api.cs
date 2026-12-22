using System.Text.Json;
using System.Text.Json.Nodes;
using MiniNinjas.Studio.Domain;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio;

/// <summary>
/// The only bridge between the page and the backend.
/// </summary>
/// <remarks>
/// ⚠ NOTHING THROWS ACROSS THIS BOUNDARY. Every method answers <c>{ok:true, …}</c> or
/// <c>{ok:false, error}</c>. This is not politeness: in a windowed build with no console an
/// exception here is completely invisible, and the symptom is a button that does nothing — which
/// the launcher spent a session learning to recognise.
/// <para>
/// ⚠ THE OPEN PROJECT IS HELD HERE, AND REPLACED WHOLE. Opening never edits the project in place;
/// see <see cref="StudioProject"/> for why that is the difference between "open a different mod"
/// working and two mods bleeding into each other.
/// </para>
/// </remarks>
/// <summary>
/// What the backend needs from whichever window it is behind (the Avalonia one or the Edge one).
/// </summary>
/// <remarks>
/// ⚠ THE BACKEND DOES NOT KNOW ITS WINDOW. It was typed to the WinForms MainForm; the launcher
/// learned with ILauncherHost that this one seam is all it takes to put a second face on it.
/// </remarks>
public interface IStudioHost
{
    /// <summary>A folder picker; null when cancelled or when this window picks folders itself.</summary>
    string? PickFolder(string title);
}

public sealed class Api
{
    /// <summary>The studio's version: ONE number, kept in <see cref="StudioUpdate.Version"/> (the updater and every exported mod read it too).</summary>
    public const string CurrentVersion = MiniNinjas.Studio.IO.StudioUpdate.Version;

    public IStudioHost? Host { get; set; }

    /// <summary>The studio's own folder: settings, imported assets, projects.</summary>
    public static string AppDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

    static string SettingsPath => Path.Combine(AppDir, "mod_studio_settings.json");
    static string AssetsDir => Path.Combine(AppDir, "game assets");

    StudioProject _project = StudioProject.New();

    // ── settings ─────────────────────────────────────────────────────────────────────────────

    /// <remarks>
    /// Same file name the Python studio used, so an existing studio folder keeps its game path
    /// instead of asking for it again.
    /// </remarks>
    static JsonObject LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonNode.Parse(File.ReadAllText(SettingsPath)) as JsonObject ?? [];
        }
        catch { }
        return [];
    }

    /// <summary>One setting as text ("" when unset) -- e.g. the update page a test build points at.</summary>
    public static string Setting(string key) => LoadSettings()[key]?.ToString()?.Trim() ?? "";

    public static void SetSetting(string key, string value) { var s = LoadSettings(); s[key] = value; SaveSettings(s); }

    static void SaveSettings(JsonObject o)
    {
        try
        {
            var tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        catch { }
    }

    public object settings()
    {
        var s = LoadSettings();
        var game = s["game_path"]?.ToString() ?? "";
        return new
        {
            ok = true,
            version = CurrentVersion,
            game_path = game,
            game_valid = GameAssets.IsGame(game),
            assets_dir = AssetsDir,
            app_dir = AppDir,
            project = new { name = _project.Name, path = _project.Path, dirty = _project.Dirty },
        };
    }

    public object set_game_path(string? path)
    {
        var p = (path ?? "").Trim().Trim('"');
        if (p.Length == 0) return new { ok = false, error = "no folder given" };
        if (!GameAssets.IsGame(p))
            return new { ok = false, error = "ninja.exe is not in that folder" };
        var s = LoadSettings();
        s["game_path"] = p;
        SaveSettings(s);
        return new { ok = true, game_path = p };
    }

    /// <summary>Let the user pick the game folder with a real folder dialog.</summary>
    public object browse_game_path()
    {
        if (Host is null) return new { ok = false, error = "no window" };
        var picked = Host.PickFolder("Where is Mini Ninjas installed?");
        if (picked is null) return new { ok = false, error = "cancelled" };
        return set_game_path(picked);
    }

    // ── importing the game's assets ──────────────────────────────────────────────────────────

    GameAssets.Progress _progress = new(0, 0, "", true, null);
    CancellationTokenSource? _importCancel;

    /// <summary>
    /// Start the import and return immediately.
    /// </summary>
    /// <remarks>
    /// ⚠ IT RUNS OFF THE UI THREAD AND IS POLLED. A ~1 GB copy on the UI thread freezes the window,
    /// and a WebView2 call that takes a minute looks exactly like a hung app. The page calls
    /// <see cref="import_progress"/> while this runs.
    /// </remarks>
    public object import_assets()
    {
        if (_importCancel is not null && !_progress.Finished)
            return new { ok = false, error = "an import is already running" };

        var game = LoadSettings()["game_path"]?.ToString() ?? "";
        if (!GameAssets.IsGame(game))
            return new { ok = false, error = "set a valid game path first" };

        _importCancel = new CancellationTokenSource();
        _progress = new GameAssets.Progress(0, 0, "starting", false, null);
        var token = _importCancel.Token;

        Task.Run(() =>
        {
            try { GameAssets.Import(game, AssetsDir, p => _progress = p, token); }
            catch (Exception e) { _progress = new GameAssets.Progress(0, 0, "", true, e.Message); }
        });
        return new { ok = true };
    }

    public object import_progress() => new
    {
        ok = true,
        done = _progress.Done,
        total = _progress.Total,
        current = _progress.Current,
        finished = _progress.Finished,
        error = _progress.Error,
    };

    public object cancel_import()
    {
        _importCancel?.Cancel();
        return new { ok = true };
    }

    /// <summary>What the studio has imported, per scene code.</summary>
    public object assets()
    {
        try
        {
            var have = GameAssets.Imported(AssetsDir);
            var game = LoadSettings()["game_path"]?.ToString() ?? "";
            int available = GameAssets.IsGame(game) ? GameAssets.LevelZips(game).Count : 0;
            return new
            {
                ok = true,
                assets_dir = AssetsDir,
                scenes = have.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                             .Select(k => new { code = k.Key, archives = k.Value }).ToArray(),
                archives = have.Values.Sum(),
                available,
            };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    // ── the asset library ────────────────────────────────────────────────────────────────────

    /// <remarks>
    /// ⚠ HELD OUTSIDE THE PROJECT, deliberately. What the game contains cannot be changed by
    /// editing, so it is not project state and must not be rebuilt (or cleared) when a different
    /// mod is opened. See StudioProject for the rule this follows.
    /// </remarks>
    AssetLibrary? _library;
    string _scanning = "";
    bool _scanDone = true;

    AssetLibrary Library => _library ??= new AssetLibrary(AssetsDir);

    /// <summary>Index the imported archives. Returns at once; poll with <see cref="scan_progress"/>.</summary>
    public object scan_assets(bool force = false)
    {
        if (!_scanDone) return new { ok = false, error = "a scan is already running" };
        _scanDone = false;
        _scanning = "starting";
        Task.Run(() =>
        {
            try { Library.Scan(w => _scanning = w, force); }
            catch (Exception e) { _scanning = "failed: " + e.Message; }
            finally { _scanDone = true; }
        });
        return new { ok = true };
    }

    public object scan_progress() => new
    {
        ok = true, finished = _scanDone, current = _scanning,
        archives = _library?.Archives.Count ?? 0,
        meshes = _library?.TotalMeshes ?? 0,
    };

    /// <summary>Every indexed archive, with what each holds.</summary>
    public object archives() => new
    {
        ok = true,
        items = Library.Archives
            .Select(a => new { scene = a.Scene, archive = a.Archive, prms = a.Prms, texs = a.Texs, meshes = a.Meshes })
            .ToArray(),
        meshes = Library.TotalMeshes,
    };

    /// <summary>The meshes in one archive, biggest first.</summary>
    public object archive_meshes(string? scene, string? archive)
    {
        if (string.IsNullOrWhiteSpace(scene) || string.IsNullOrWhiteSpace(archive))
            return new { ok = false, error = "no archive named" };
        var l = Library.Meshes(scene!, archive!);
        return new
        {
            ok = true,
            items = l.Select(m => new
            {
                file = m.File, vertex = m.Vertex, index = m.Index, verts = m.Verts, tris = m.Tris,
            }).ToArray(),
        };
    }

    /// <summary>
    /// One mesh's geometry for the viewport.
    /// </summary>
    /// <remarks>
    /// Positions are flattened into one array rather than sent as objects: a 40,000-vertex mesh as
    /// `[{x,y,z},…]` is several megabytes of JSON for the same numbers.
    /// </remarks>
    public object mesh(string? scene, string? archive, string? file, int vertex = 0, int index = 0)
    {
        if (scene is null || archive is null || file is null)
            return new { ok = false, error = "no mesh named" };
        var g = MeshGeometry(scene, archive, file, vertex, index);
        if (g is null) return new { ok = false, error = "that mesh could not be read" };
        var (flat, tris) = g.Value;
        return new { ok = true, positions = flat, indices = tris, verts = flat.Length / 3, tris = tris.Length / 3 };
    }

    /// <summary>
    /// One mesh's geometry as flat arrays, for a window that draws it itself (the Avalonia viewport).
    /// </summary>
    /// <remarks>
    /// The same numbers <see cref="mesh"/> answers, without the JSON: a native viewport would only
    /// serialize a 40,000-vertex mesh to parse it straight back.
    /// </remarks>
    public (float[] Positions, int[] Indices)? MeshGeometry(string scene, string archive, string file, int vertex, int index)
    {
        try
        {
            var g = Library.Geometry(scene, archive, file, vertex, index);
            if (g is null) return null;
            var (verts, tris) = g.Value;
            var flat = new float[verts.Count * 3];
            for (int i = 0; i < verts.Count; i++)
            {
                flat[i * 3] = verts[i].X; flat[i * 3 + 1] = verts[i].Y; flat[i * 3 + 2] = verts[i].Z;
            }
            return (flat, tris.ToArray());
        }
        catch { return null; }
    }

    // ── the ninjas and named props (built from the game: SubjectsBuild, CatalogueBuild) ──────

    /// <summary>The imported game-assets folder (for windows that read it directly).</summary>
    public static string AssetsPath => AssetsDir;

    string? PyFolder() => PyStudio.FindFolder(LoadSettings()["py_studio_path"]?.ToString(), AppDir);

    /// <summary>
    /// Where an Open dialog starts: the Python studio's mods folder when one sits nearby (its
    /// .mnstudio projects open here). Only a starting folder -- nothing is read from that studio.
    /// </summary>
    public object py_studio()
    {
        try { return new { ok = true, projects = PyStudio.ProjectsDir(PyFolder()) }; }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    /// <summary>The named props, alphabetical.</summary>
    public object entities() => new
    {
        ok = true,
        items = PyStudio.Entities(AssetsDir).Select(e => new { id = e.Id, name = e.Name, tris = e.Tris, basis = e.Basis }).ToArray(),
    };

    /// <summary>This studio's own catalogue (built from the game: CatalogueBuild) -- never the Python studio's.</summary>
    internal List<Catalogue.Entry> CatalogueRows() => Catalogue.Load(AssetsDir);

    /// <summary>Drop the cached catalogue (after a rebuild).</summary>
    internal static void ForgetCatalogue() => Catalogue.Forget();

    /// <summary>Import one catalogue prop into game assets/entities (its mesh, textures and asset.json).</summary>
    public string ImportCatalogue(string id)
    {
        var e = CatalogueRows().FirstOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("that prop is not in the catalogue");
        var levels = PlaceAsset.ShippedLevels(CleanGame(), GamePath(), LevelBuild.PlayDir(AppDir, GamePath()));
        return Catalogue.Import(AssetsDir, e, levels);
    }

    static readonly Dictionary<string, uint[]?> _partWords3 = [];

    /// <summary>Each visible part's prim-header word 3 for an imported entity, read from the level it ships in (cached; null when not found).</summary>
    internal uint[]? PartWords3(string id)
    {
        lock (_partWords3) if (_partWords3.TryGetValue(id, out var have)) return have;
        uint[]? got = null;
        try
        {
            var aj = Path.Combine(AssetsDir, "entities", id, "asset.json");
            if (JsonNode.Parse(PyStudio.JsonText(aj)) is JsonObject a)
            {
                var levels = PlaceAsset.ShippedLevels(GamePath(), LevelBuild.PlayDir(AppDir, GamePath()));
                foreach (var n in a["found_in"] as JsonArray ?? [])
                {
                    if (n is not JsonObject f || !levels.TryGetValue(f["level"]?.ToString() ?? "", out var src)) continue;
                    var vis = Prm.PropParts(src.Prm, src.Mat, (int)PyStudio.N(f["prim"])).Where(p => !p.Collision).ToList();
                    if (vis.Count == 0 || PlaceAsset.PartsId(vis) != id) continue;
                    got = [.. vis.Select(p => p.Words.Length > 3 ? p.Words[3] : 0u)];
                    break;
                }
            }
        }
        catch { }
        lock (_partWords3) return _partWords3[id] = got;
    }

    /// <summary>The ninjas first, then gear -- only those whose parts are in subjects.json.</summary>
    public object subjects() => new
    {
        ok = true,
        have = PyStudio.HasSubjects(AssetsDir),
        items = PyStudio.Subjects.Select(s => new { key = s.Key, label = s.Label, glyph = s.Glyph, hint = s.Hint, ninja = s.IsNinja }).ToArray(),
    };

    readonly object _shippedGate = new();

    /// <summary>A named prop, imported from this studio's game catalogue when it is not here yet (a project made elsewhere uses it). False when the catalogue has no such prop.</summary>
    public bool EnsureEntity(string id)
    {
        if (id.Length == 0 || id.Any(c => !char.IsLetterOrDigit(c))) return false;
        if (File.Exists(Path.Combine(AssetsDir, "entities", id, "asset.json"))) return true;
        try { ImportCatalogue(id); return File.Exists(Path.Combine(AssetsDir, "entities", id, "asset.json")); }
        catch { return false; }
    }

    /// <summary>A prop's textured parts (mesh.obj groups + their PNGs); a see-through one gets its vertex alpha read from the game first.</summary>
    public List<MeshPart>? EntityParts(string id)
    {
        if (id.Any(c => !char.IsLetterOrDigit(c))) return null;
        var dir = Path.Combine(AssetsDir, "entities", id);
        if (!File.Exists(Path.Combine(dir, "valpha.json")))
        {
            try
            {
                if (JsonNode.Parse(PyStudio.JsonText(Path.Combine(dir, "asset.json")))?["parts"] is JsonArray ps
                    && ps.OfType<JsonObject>().Any(p => p["transparent"]?.GetValue<bool>() == true))
                    lock (_shippedGate) Catalogue.VertexAlpha(AssetsDir, id, _shipped ??= PlaceAsset.ShippedLevels(GamePath(), LevelBuild.PlayDir(AppDir, GamePath())));
            }
            catch (Exception e) { PyStudio.LastError = e.Message; }
        }
        return PyStudio.EntityParts(dir);
    }

    Dictionary<string, PlaceAsset.Source>? _shipped;

    /// <summary>A ninja's (or gear's) textured parts, grouped by texture name.</summary>
    public List<MeshPart>? SubjectParts(string key) =>
        PyStudio.Subjects.FirstOrDefault(s => s.Key == key) is { } s ? PyStudio.SubjectParts(AssetsDir, s) : null;

    /// <summary>A prop's palette picture: the one this studio drew from the game, else an older one already here.</summary>
    public string? Thumb(string id)
    {
        if (id.Any(c => !char.IsLetterOrDigit(c))) return null;
        // the pictures this studio drew from the game files first (CatalogueBuild.Thumbs), then any
        // already here; nothing is fetched from the Python studio any more
        var own = Path.Combine(CatalogueBuild.ThumbDir(AssetsDir), id + ".png");
        if (File.Exists(own)) return own;
        if (PyStudio.ThumbPath(AssetsDir, id) is { } p) return p;
        return null;
    }

    /// <summary>
    /// The ground catalogue -- every ground texture of the game with a picture, and the grasses
    /// (ground_palette.json + ground_palette/) -- built from the game by <see cref="PaletteBuild"/>.
    /// Null until it has been built.
    /// </summary>
    public string? GroundPaletteDir() =>
        File.Exists(PaletteBuild.GroundFile(AssetsDir)) && Directory.Exists(PaletteBuild.Dir(AssetsDir)) ? PaletteBuild.Dir(AssetsDir) : null;

    /// <summary>The game folder from Settings ("" when none is set).</summary>
    public string GamePath() => LoadSettings()["game_path"]?.ToString() ?? "";

    /// <summary>
    /// The game as installed, when Settings names the launcher's ModdedGame copy. ⚠ What the studio LISTS
    /// comes from here: in the copy the player's mods are baked into the levels, and their hammer was
    /// shown (and would have been exported) as Futo's own.
    /// </summary>
    public string CleanGame() => GamePath() is { Length: > 0 } g ? LevelBuild.PristineGame(g) : "";

    /// <summary>Where Mod Builder writes mods: the folder chosen in it, else the launcher's beside this studio.</summary>
    public string? ModsDir()
    {
        var p = LoadSettings()["mods_path"]?.ToString();
        if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) return p;
        return ModExport.FindLauncherMods(AppDir);
    }

    public void SetModsDir(string path) { var s = LoadSettings(); s["mods_path"] = path; SaveSettings(s); }

    /// <summary>The mod details Mod Builder last used (name, author, version, description).</summary>
    public JsonObject ModDetails() => LoadSettings()["mod_details"] as JsonObject is { } o ? (JsonObject)o.DeepClone() : [];

    public void SetModDetails(JsonObject o) { var s = LoadSettings(); s["mod_details"] = o.DeepClone(); SaveSettings(s); }

    /// <summary>One target's textured parts (the Python studio's TARGETS), grouped by texture slot.</summary>
    public List<MeshPart>? TargetParts(string key) =>
        PyStudio.Targets.FirstOrDefault(t => t.Key == key) is { } t ? PyStudio.TargetParts(AssetsDir, t) : null;

    public (float[] Positions, int[] Indices)? EntityGeometry(string id)
    {
        if (id.Any(c => !char.IsLetterOrDigit(c))) return null;          // an id, never a path
        return PyStudio.Obj(Path.Combine(AssetsDir, "entities", id, "mesh.obj"));
    }

    /// <summary>What a subject reads as (for <c>--dump</c> checks): vertex and triangle counts, or why not.</summary>
    public object subject_stats(string? key)
    {
        try
        {
            var g = SubjectGeometry(key ?? "");
            return g is null ? new { ok = false, error = PyStudio.LastError } : new { ok = true, verts = g.Value.Positions.Length / 3, tris = g.Value.Indices.Length / 3 };
        }
        catch (Exception e) { return new { ok = false, error = e.ToString() }; }
    }

    public (float[] Positions, int[] Indices)? SubjectGeometry(string key) =>
        PyStudio.Subjects.FirstOrDefault(s => s.Key == key) is { } s ? PyStudio.Subject(AssetsDir, s) : null;

    public object open_assets_folder()
    {
        try
        {
            Directory.CreateDirectory(AssetsDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AssetsDir)
            { UseShellExecute = true });
            return new { ok = true };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }
}
