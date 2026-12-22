using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Launcher;

/// <summary>
/// Everything the page can call. Method names match the Python <c>Api</c> class exactly, because
/// the interface is the same file and calls them by name.
/// <para>
/// ⚠ Config is handled as OPAQUE JSON. The Python launcher's config.json grew organically and the
/// page reads keys this class never needs to know about (appearance, shader blocks, per-mod
/// options). Round-tripping it as a JsonObject means the same file keeps working in both launchers
/// and no key can be silently dropped by a C# model that forgot about it.
/// </para>
/// </summary>
public sealed partial class Api
{
    // Continues the Python launcher's series (it shipped 2.1), rather than restarting at 3.0:
    // the updater compares versions numerically, and users see one continuous history.
    public const string CurrentVersion = "2.8";

    /// <summary>
    /// The window this backend is behind — the Edge interface or the native one.
    /// </summary>
    /// <remarks>
    /// ⚠ AN INTERFACE, NOT A FORM. Typing this as MainForm tied the whole backend to the HTML
    /// interface for no reason: nothing in here draws anything, it only reports progress and asks
    /// for a folder now and then. See ILauncherHost.
    /// </remarks>
    public ILauncherHost? Host { get; set; }

    public static string AppDir { get; } =
        Path.GetDirectoryName(Environment.ProcessPath ?? Assembly.GetExecutingAssembly().Location)!;
    static string ModsDir     => Path.Combine(AppDir, "mods");
    /// <summary>A mod's id: its path inside mods/ ("Bow.zip", or "Weapons Pack/mods/Bow.zip" in a pack; <see cref="ModPacks"/>).</summary>
    public static string ModId(string path) => ModPacks.IdOf(ModsDir, path);
    /// <summary>The file (or pack folder) a mod id names, or null when it would lead out of mods/.</summary>
    public static string? ModPath(string? id) => ModPacks.PathOf(ModsDir, id);
    static string ShadersDir  => Path.Combine(AppDir, "shaders");
    static string ChangelogDir=> Path.Combine(AppDir, "changelog");
    static string ConfigPath  => Path.Combine(AppDir, "config.json");
    static string ModdedGame  => Path.Combine(AppDir, "ModdedGame");
    static string AchvIconDir => Path.Combine(AppDir, "achievements");
    static string CacheDir    => Path.Combine(AppDir, "cache", "compiled");
    static string StatePath   => Path.Combine(AppDir, "cache", "applied.json");

    // ── the interface itself ────────────────────────────────────────────────────────────────
    public static string LoadUiHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("index.html"));
        if (name is not null)
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
        // running from source: the file sits beside the project
        var dev = Path.Combine(AppDir, "..", "..", "..", "..", "ui", "index.html");
        if (File.Exists(dev)) return File.ReadAllText(dev);
        return "<h1 style='font:14px sans-serif;color:#fff'>ui/index.html was not bundled</h1>";
    }

    // ── config ──────────────────────────────────────────────────────────────────────────────
    static JsonObject LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath) &&
                JsonNode.Parse(File.ReadAllText(ConfigPath)) is JsonObject o) return o;
        }
        catch { }
        return new JsonObject
        {
            ["game_path"] = "", ["enabled_mods"] = new JsonArray(), ["install_hash"] = ""
        };
    }

    /// <summary>
    /// The look a fresh install opens with — the "Cinematic" appearance preset.
    /// ⚠ Applied only where a setting is ABSENT, so someone who has tuned their own values keeps
    /// them. The page reads these directly (ui_bg_blur, ui_bg_zoom, ui_glass, ui_bg_dim) and a
    /// missing key leaves the background unstyled.
    /// </summary>
    static readonly (string Key, int Value)[] AppearanceDefaults =
        [("ui_glass", 90), ("ui_bg_blur", 26), ("ui_bg_dim", 55), ("ui_bg_zoom", 125)];

    static JsonObject WithAppearance(JsonObject cfg)
    {
        bool added = false;
        foreach (var (k, v) in AppearanceDefaults)
            if (cfg[k] is null) { cfg[k] = v; added = true; }
        if (added) { try { SaveConfig(cfg); } catch { } }
        return cfg;
    }

    static void SaveConfig(JsonObject cfg) =>
        File.WriteAllText(ConfigPath, cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    public object get_init() => new
    {
        config  = WithAppearance(LoadConfig()),
        mods    = DiscoverMods(),
        packs   = DiscoverPacks(),
        bg_uris = BackgroundUris(),
        logo    = LogoUri(),
        has_hbm = Directory.Exists(Path.Combine(AppDir, "..", "..", "..", "scripts", "python", "HBM_GMSTool")),
        version = CurrentVersion,
    };

    // ── the skins and the account ───────────────────────────────────────────────────────────
    Skins.SkinInventory? _skins;
    IAccounts? _accounts;
    AccountsEnv? _env;

    /// <summary>The Inventory: the skins there are and which are worn (skins.db).</summary>
    public Skins.SkinInventory Wardrobe => _skins ??= new Skins.SkinInventory(AppDir, ModsDir, EnabledModNames,
        on =>
        {
            var cfg = LoadConfig();
            cfg["enabled_mods"] = new JsonArray([.. on.Select(x => (JsonNode)x)]);
            SaveConfig(cfg);
        },
        fn =>
        {
            if (_gbLinks.Count == 0) _gbLinks = LoadGbLinks();
            return _gbLinks.GetValueOrDefault(fn) is { } l ? (l.name, l.author) : null;
        })
    {
        // multiplayer: what the logged-in account owns and wears (Accounts, Items.cs)
        Online = new(item => Accounts.Me is { } a && Accounts.Owns(a.Key, item),
                     () => Accounts.Me is { } a ? Accounts.LoadoutOf(a.Key) : null,
                     worn => Accounts.KeepLoadout(worn)),
    };

    /// <summary>The Inventory has been opened (or used) since the launcher started.</summary>
    public bool WardrobeOpen => _skins is not null;

    /// <summary>Which accounts are in use: a developer's pick in Settings, Live for players once it exists (<see cref="Environments"/>).</summary>
    public AccountsEnv AccountsEnv => _env ??= Environments.Current(LoadConfig());

    /// <summary>Logging in, profiles, friends, items: the accounts of <see cref="AccountsEnv"/>.</summary>
    public IAccounts Accounts
    {
        get
        {
            if (_accounts is { } a) return a;
            a = _accounts = Environments.Open(AccountsEnv);
            a.Changed += OnAccountsChanged;
            return a;
        }
    }

    /// <summary>
    /// The accounts changed without this launcher doing it (the online check-in: a new profile, a picture arrived, the
    /// server logged it out). ⚠ Raised on a background thread.
    /// </summary>
    public event Action? AccountsChanged;
    void OnAccountsChanged() => AccountsChanged?.Invoke();

    /// <summary>Another environment was picked (and saved): its accounts are the ones used from now on.</summary>
    public void ReopenAccounts()
    {
        if (_accounts is { } old)
        {
            old.Changed -= OnAccountsChanged;
            (old as IDisposable)?.Dispose();
            GamePass.Forget();      // (the game's online servers belong to that environment's login)
        }
        _env = null;
        _accounts = null;
    }

    // ── how the game is played (the arrow beside Launch, the author 2026-12-21) ──────────────────────
    /// <summary>"modded", "vanilla" (no mods, skins or snowballs) or "vanillapp" (Vanilla++: Snowballs + <see cref="VanillaPlusCommands"/>
    /// + what the Inventory wears, the author 2026-12-21).</summary>
    string _mode = "modded";

    /// <summary>The Inventory may change the running game: it was started Modded or Vanilla++ (they wear it).</summary>
    public bool LiveAllowed => _mode != "vanilla";

    /// <summary>Vanilla++: the console settings it plays with (the author: cherry bomb 50, time bomb 80, bodyshot 35, darts 15).</summary>
    public const string VanillaPlusCommands = "cherrybombdamage 50;timebombdamage 80;bodyshot 35;dartdamage 15";

    /// <summary>
    /// The launcher's built-in "Snowballs" mod (snow piles and snowballs, all in the in-game console): on unless Mods
    /// turned it off (<c>snowballs_mod</c>).
    /// </summary>
    /// <summary>Where the game's <c>screenshot</c> command puts its pictures: beside the launcher (the author 2026-12-21).</summary>
    public static string ScreenshotsDir => Path.Combine(AppDir, "screenshots");
    public static bool SnowballsMod() => LoadConfig()["snowballs_mod"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
    /// <summary>The built-in Vanilla Enhanced mod (<c>enhanced_mod</c>, on unless switched off): the potions' own looks (Potions).</summary>
    public static bool EnhancedMod() => LoadConfig()["enhanced_mod"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
    /// <summary>
    /// Items still being tested (the author 2026-12-23: "for mod launcher i also dont want too include flask of ki. flask of iron skin. shadow
    /// step and flask of strenght"): the Flask of Strength, Flask of Ki, Flask of Iron Skin and Shadow Step are left out of a release
    /// build (<c>-p:ShipBuild=true</c>) -- no row in Mods, never on in a game. The Flask of Speed stays.
    /// </summary>
#if SHIP_BUILD
    public static readonly bool TestItems = false;
#else
    public static readonly bool TestItems = true;
#endif
    /// <summary>The built-in Flask of Strength mod (<c>flask_strength_mod</c>, on unless switched off): a potion of more damage (overlay FlaskItems).</summary>
    public static bool FlaskStrengthMod() => TestItems && (LoadConfig()["flask_strength_mod"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b);
    /// <summary>The built-in Flask of Speed mod (<c>flask_speed_mod</c>, on unless switched off): a potion to run, attack and aim faster.</summary>
    public static bool FlaskSpeedMod() => LoadConfig()["flask_speed_mod"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
    /// <summary>The built-in Flask of Ki mod (<c>flask_ki_mod</c>, on unless switched off): a potion that fills the Ki meter.</summary>
    public static bool FlaskKiMod() => TestItems && (LoadConfig()["flask_ki_mod"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b);
    /// <summary>The built-in Flask of Iron Skin mod (<c>flask_iron_mod</c>, on unless switched off): a potion of less damage taken.</summary>
    public static bool FlaskIronMod() => TestItems && (LoadConfig()["flask_iron_mod"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b);
    /// <summary>The built-in Shadow Step mod (<c>shadow_step_mod</c>, on unless switched off): an item that blinks you a few meters ahead.</summary>
    public static bool ShadowStepMod() => TestItems && (LoadConfig()["shadow_step_mod"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b);
    /// <summary>Is Vanilla Enhanced in this launch: always in Vanilla++, as its tick says in Modded, never in Vanilla.</summary>
    bool EnhancedOn => _mode == "vanillapp" || (_mode == "modded" && EnhancedMod());
    /// <summary>Is the built-in Flask of Speed in this launch (as the Snowballs mod): its potion, and its own model in the hand.</summary>
    bool FlaskSpeedOn => _mode == "vanillapp" || (_mode == "modded" && FlaskSpeedMod());

    /// <summary>The mods that are switched on, in order.</summary>
    public static List<string> EnabledModNames() =>
        [.. (LoadConfig()["enabled_mods"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0)];

    static readonly string[] ImgExt = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];

    /// <summary>
    /// The wallpapers behind the interface, as data URIs.
    /// <para>
    /// ⚠ Passed through UNCHANGED rather than re-encoded. The Python version decodes each one and
    /// re-saves it as JPEG at quality 85 to cap the payload, which needs an image library; these
    /// files are a tenth of a megabyte each, so handing the browser the original bytes is both
    /// simpler and better quality. Top level only, matching the Python, so the subfolders
    /// ("origins pack", "extra", ...) stay as collections the user picks from by hand.
    /// </para>
    /// </summary>
    static List<string> BackgroundUris()
    {
        var outp = new List<string>();
        var dir = Path.Combine(AppDir, "background");
        if (!Directory.Exists(dir)) return outp;
        foreach (var f in Directory.GetFiles(dir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            if (!ImgExt.Contains(ext)) continue;
            try
            {
                var mime = ext is ".jpg" or ".jpeg" ? "image/jpeg"
                         : ext == ".png" ? "image/png"
                         : ext == ".webp" ? "image/webp" : "image/bmp";
                outp.Add($"data:{mime};base64," + Convert.ToBase64String(File.ReadAllBytes(f)));
            }
            catch { }
        }
        return outp;
    }

    /// <summary>
    /// The logo, with its white background knocked out and scaled to 170px wide — the same two
    /// steps the Python version does, because the artwork has an opaque white box around it that
    /// would otherwise sit on the dark interface as a bright rectangle.
    /// </summary>
    static string LogoUri()
    {
        var p = Path.Combine(AppDir, "logo", "logo.png");
        if (!File.Exists(p)) return "";
        try
        {
            var img = Png.Decode(File.ReadAllBytes(p));
            for (int i = 0; i < img.Pixels.Length; i += 4)
                if (img.Pixels[i] > 245 && img.Pixels[i + 1] > 245 && img.Pixels[i + 2] > 245)
                    img.Pixels[i + 3] = 0;
            int nw = 170, nh = Math.Max(1, img.Height * 170 / img.Width);
            return "data:image/png;base64," + Convert.ToBase64String(Png.Encode(img.Resize(nw, nh)));
        }
        catch { return ""; }
    }

    /// <summary>
    /// Has the person asked for the native window? (`"native_ui": true` in config.json.)
    /// </summary>
    /// <remarks>
    /// Read before any window exists, so it cannot go through the usual config object. A missing
    /// key means no: the HTML interface is still the complete one.
    /// </remarks>
    public static bool NativeUiWanted()
    {
        try
        {
            var cfg = LoadConfig();
            if (cfg["native_ui"] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
            if (cfg["shader"] is JsonObject sh && sh["native_ui"] is JsonValue sv
                && sv.TryGetValue<bool>(out var sb)) return sb;
        }
        catch { }
        return false;
    }

    public object save_cfg(JsonNode? cfg)
    {
        // the interface sends back the config as it read it: what the backend keeps in there stays
        if (cfg is JsonObject o)
        {
            if (LoadConfig()["fixes"] is { } mine) o["fixes"] = mine.DeepClone();
            SaveConfig(o);
            // a mod ticked or unticked dresses or undresses the ninjas (only once the Inventory is in use:
            // until then there is no hurry, it looks when it is opened and when the game is launched)
            if (_skins is { } skins) _ = Task.Run(() => { try { skins.Notice(); } catch { } });
        }
        // the achievement toggle takes effect immediately rather than at the next launch
        try { if (_achvWatch is null) StartAchievementWatch(); else StartOrStopAchievementWatch(); } catch { }
        return new { ok = true };
    }

    void StartOrStopAchievementWatch()
    {
        if (!AchvPopupOn()) StopAchievementWatch();
    }

    // ⚠ PLAIN VALUES, not {ok,...}. The page does `cfg.game_path = await auto_detect()`, so an
    // object here is stored verbatim as the path and nothing downstream can find ninja.exe.
    public object is_valid_game(string? path) => IsGame(path);

    static bool IsGame(string? p) =>
        !string.IsNullOrWhiteSpace(p) && File.Exists(Path.Combine(p, "ninja.exe"));

    public object? auto_detect() => SteamFind.FindGame();

    public object? browse_folder() =>
        Host?.PickFolder("Pick the Mini Ninjas folder (the one with ninja.exe)");

    public object input_scan_ms() => new { ms = (int?)null };

    // ── mods ────────────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Every mod file in the mods folder.
    /// </summary>
    /// <remarks>
    /// ⚠ .tpf FILES COUNT AS MODS. This globbed only *.zip, so Texmod texture mods never
    /// appeared in the list at all - which is the real reason they stopped working in this build,
    /// before anything about injecting them came into it. A .tpf carries no manifest, so it simply
    /// shows up under its own file name.
    /// <para>
    /// ⚠ AND THE MODS IN THE PACKS (<see cref="ModPacks"/>): every folder in mods/ is a pack, and its mods come after the
    /// loose ones, each pack's together. A pack ZIP is not a mod: it waits to be unpacked (<see cref="unpack_packs"/>).
    /// </para>
    /// </remarks>
    internal static string[] ModFiles() => ModPacks.AllMods(ModsDir);

    /// <summary>
    /// Is this a Texmod texture mod — a bare .tpf, or a .zip that wraps one?
    /// </summary>
    /// <remarks>
    /// ⚠ THE ZIP CASE IS THE COMMON ONE, NOT THE EDGE CASE. Checking only the extension looks
    /// right until you install from Browse: GameBanana serves these as .zip (the real "Hiro Gray
    /// Camo" download is a zip containing "Hiro Gray Camo/Hiro Gray Camo.tpf"), so an
    /// extension-only test would file every downloaded texture mod as an ordinary zip mod and the
    /// injector would never be told about it. The reader unwraps such a zip transparently.
    /// <para>
    /// Results are cached by path, size and write time, because this is called for every mod on
    /// every listing and opening each zip each time would make the Mods tab crawl.
    /// </para>
    /// </remarks>
    static readonly Dictionary<string, bool> _tpfCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsTpf(string path)
    {
        if (path.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase)) return true;
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;
            var key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            lock (_tpfCache)
            {
                if (_tpfCache.TryGetValue(key, out var hit)) return hit;
                bool found;
                using (var z = System.IO.Compression.ZipFile.OpenRead(path))
                    found = z.Entries.Any(e =>
                        e.FullName.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase));
                _tpfCache[key] = found;
                return found;
            }
        }
        catch { return false; }
    }

    static List<object> DiscoverMods()
    {
        var list = new List<object>();
        if (!Directory.Exists(ModsDir)) return list;
        // read once for the whole listing, not per mod
        _gbLinks = LoadGbLinks();
        var codeAllowed = CodeMods.Allowed(AppDir);
        var updates = ReadUpdates();       // the last update check (ApiUpdates)
        foreach (var p in ModFiles())
        {
            // (the id: a mod in a pack is "Pack/…/Bow.zip", so two packs can both have a Bow.zip)
            string fn = ModId(p), name = Path.GetFileNameWithoutExtension(p);
            string desc = "", author = "", version = "", studio = "", madeWith = "", minL = "";
            bool hasConsole = false, hasCode = false;
            string codeNeeds = "";
            int levels = 0, sounds = 0;
            string[] outdated = [];
            // ⚠ A .tpf IS NOT A ZIP. It is XOR-obfuscated, so reading it as a mod package fails and
            // would leave every field blank. They carry no manifest at all, so they are described
            // here rather than shown as an unexplained bare filename.
            bool tpf = IsTpf(p);
            string category = "";
            // ⚠ THIS IS WHAT MAKES A MOD "COMMUNITY" IN THE INTERFACE. The page treats a non-empty
            // gb_profile_url as the marker for "installed through Browse", and uses it to credit
            // the author and link back to the submission - so a mod with no link recorded shows no
            // attribution at all, which is what was happening to everything installed from Browse.
            var gbLink = _gbLinks.GetValueOrDefault(fn);
            string gbUrl = gbLink?.profile_url ?? "";
            if (gbLink is not null)
            {
                if (gbLink.name.Length > 0) name = gbLink.name;
                if (gbLink.author.Length > 0) author = gbLink.author;
            }
            if (tpf)
            {
                int n = TpfTargetCount(p);
                desc = n > 0
                    ? $"Texmod texture pack — replaces {n} texture{(n == 1 ? "" : "s")}, live while the game runs."
                    : "Texmod texture pack — applied live while the game runs.";
                category = "texture";
                // ⚠ NOT OVER A NAME WE ALREADY KNOW. A zip wrapping a .tpf has no manifest, so the
                // filename is the best guess - but a mod downloaded from GameBanana already told
                // us its real name, and this line was throwing it away ("hiro_gray_camo").
                if (!p.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase) &&
                    (gbLink?.name ?? "").Length == 0)
                    name = Path.GetFileNameWithoutExtension(p);
            }
            else
            {
                try
                {
                    using var m = ModPackage.Open(p);
                    var man = m.Manifest;
                    if (man is not null)
                    {
                        name     = man.name ?? name;
                        desc     = man.description ?? "";
                        author   = man.author ?? "";
                        version  = man.version ?? "";
                        hasConsole = !string.IsNullOrEmpty(man.changes?.console_script);
                        hasCode = CodeMods.HasCode(man);
                        codeNeeds = man.code?.needs ?? "";
                        levels   = man.changes?.levels?.Count ?? 0;
                        sounds   = man.changes?.sounds?.Count ?? 0;
                        // a level baked on an older template/builder than this launcher's: rebake it in Mod Studio
                        outdated = [.. (man.changes?.levels ?? []).Select(MiniNinjas.Studio.IO.LevelMod.Outdated).OfType<string>()];
                    }
                    studio = ReadRaw(p, "studio_version"); madeWith = ReadRaw(p, "made_with_launcher");
                    // ⚠ the C# studio's first builds wrote "cs-1.0" ("Mod Studio vcs-1.0" on the card):
                    // they ARE its first version, 1.5 -- the C# studio continues the Python numbers (last 1.4)
                    if (studio.StartsWith("cs", StringComparison.OrdinalIgnoreCase)) studio = "1.5";
                    minL   = ReadRaw(p, "min_launcher");
                }
                catch { }
            }
            list.Add(new
            {
                path = p, filename = fn, id = fn, name, desc, author, version,
                // the pack it is in (its folder in mods/), or "" for a mod of its own: the Mods tab draws it under the pack
                pack = ModPacks.PackOf(fn),
                category = "", levels, sounds, levels_outdated = outdated, has_console = hasConsole, console_enabled = false,
                // a mod that runs a program or DLL of its own (CodeMods): the row says so, and turning it on asks
                has_code = hasCode, code_allowed = hasCode && codeAllowed.Contains(fn), code_needs = codeNeeds,
                has_bake = false, studio_version = studio, made_with_launcher = madeWith,
                // ⚠ THE PAGE KEYS THE "Texmod" BADGE OFF `format`, not off the category or the
                // extension: `m.format === 'texmod-tpf'`. Nothing emitted this field at all, which
                // is why a .tpf showed up as an ordinary mod with no tag on it.
                format = tpf ? "texmod-tpf" : "",
                min_launcher = minL, needs_newer = false, thumb = (string?)null,
                // the row leaves a 28px gap only for a mod that has a picture to put in it
                has_thumb = HasThumb(p),
                gb_profile_url = gbUrl, gb_author_url = gbLink?.submitter_url ?? "",
                views = 0, likes = 0, submitter_subscribers = 0,
                // a newer file on GameBanana ("v1.1, Dec 22, 3 MB"), and a guess by name to ask about (ApiUpdates)
                update = UpdateText(UpdateOf(updates, fn).Update),
                gb_guess_id = UpdateOf(updates, fn).Suggest?["gb_id"]?.ToString() ?? "",
                gb_guess_name = UpdateOf(updates, fn).Suggest?["name"]?.ToString() ?? "",
                gb_guess_author = UpdateOf(updates, fn).Suggest?["author"]?.ToString() ?? "",
            });
        }
        return list;
    }

    /// <summary>The game's own main.ini, beside its saves — the one its display settings live in.</summary>
    static IEnumerable<string> UserInis()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        foreach (var root in new[]
                 {
                     Path.Combine(home, "Saved Games", "Eidos", "Mini Ninjas"),
                     Path.Combine(docs, "Eidos", "Mini Ninjas"),
                 })
        {
            var p = Path.Combine(root, "main.ini");
            if (File.Exists(p)) yield return p;
        }
    }

    /// <summary>Take any windowed-mode lines out of a main.ini, leaving everything else alone.</summary>
    static void StripWindowMode(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var text = File.ReadAllText(path);
            var kept = new List<string>();
            bool found = false;
            foreach (var line in text.Split('\n'))
            {
                var low = line.Trim().ToLowerInvariant();
                if (low == "window" || low.StartsWith("resolution")) { found = true; continue; }
                kept.Add(line.TrimEnd('\r'));
            }
            if (!found) return;
            File.WriteAllText(path, string.Join(Environment.NewLine, kept).TrimEnd() + Environment.NewLine);
        }
        catch { }
    }

    static string ReadRaw(string zip, string key)
    {
        try
        {
            using var m = ModPackage.Open(zip);
            var j = JsonNode.Parse(Encoding.UTF8.GetString(m.Read("mod.json")));
            return j?[key]?.ToString() ?? "";
        }
        catch { return ""; }
    }

    public object list_mods() => DiscoverMods();

    /// <summary>The packs (<see cref="ModPacks"/>): one row each in the Mods tab, their mods under them.</summary>
    static List<object> DiscoverPacks()
    {
        var list = new List<object>();
        if (_gbLinks.Count == 0) _gbLinks = LoadGbLinks();
        var updates = ReadUpdates();
        foreach (var dir in ModPacks.Folders(ModsDir))
        {
            var mods = ModPacks.ModsIn(dir);
            if (mods.Count == 0) continue;          // a folder with no mods in it is no pack
            var info = ModPacks.Read(dir);
            var link = _gbLinks.GetValueOrDefault(info.Folder + "/");
            list.Add(new
            {
                folder = info.Folder,
                name = info.Name,
                author = info.Author.Length > 0 ? info.Author : link?.author ?? "",
                desc = info.Description,
                version = info.Version,
                count = mods.Count,
                gb_profile_url = info.ProfileUrl.Length > 0 ? info.ProfileUrl : link?.profile_url ?? "",
                gb_author_url = info.AuthorUrl.Length > 0 ? info.AuthorUrl : link?.submitter_url ?? "",
                has_thumb = info.Picture is not null,
                update = UpdateText(UpdateOf(updates, info.Folder + "/").Update),
                gb_guess_id = UpdateOf(updates, info.Folder + "/").Suggest?["gb_id"]?.ToString() ?? "",
                gb_guess_name = UpdateOf(updates, info.Folder + "/").Suggest?["name"]?.ToString() ?? "",
                gb_guess_author = UpdateOf(updates, info.Folder + "/").Suggest?["author"]?.ToString() ?? "",
            });
        }
        return list;
    }

    /// <summary>A pack's picture, as a data URI.</summary>
    public object get_pack_thumb(string? folder)
    {
        try
        {
            if (ModPath(folder) is not { } dir || !Directory.Exists(dir) || ModPacks.Read(dir).Picture is not { } pic)
                return new { ok = false };
            return new { ok = true, data_uri = ThumbDataUri(pic, File.ReadAllBytes(pic)) };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    public object open_pack_folder(string? folder) =>
        ModPath(folder) is { } dir && Directory.Exists(dir) ? OpenFolder(dir) : new { ok = false, error = "that pack is not there any more" };

    // ── pack zips: unpacked into a folder of their own ──────────────────────────────────────

    /// <summary>Zips unpacked this session that are still there (the Recycle Bin and the rename both failed): never twice.</summary>
    static readonly HashSet<string> _unpackedOnce = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The zips in mods/ that are packs (or wrap one mod), waiting to be unpacked (<see cref="ModPacks.Waits"/>).</summary>
    static List<string> PackZipsWaiting()
    {
        if (!Directory.Exists(ModsDir)) return [];
        lock (_unpackedOnce)
            return [.. Directory.GetFiles(ModsDir, "*.zip").Where(p => ModPacks.Waits(p) && !_unpackedOnce.Contains(Stamp(p)))];
    }

    static string Stamp(string p)
    {
        var fi = new FileInfo(p);
        return $"{p}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
    }

    public object packs_waiting() => new { ok = true, count = PackZipsWaiting().Count };

    static readonly SemaphoreSlim _unpacking = new(1, 1);

    /// <summary>
    /// Every pack zip in mods/ unpacked into a folder of its own, and the zip put in the Recycle Bin (<see cref="ModPacks"/>).
    /// A zip that only wraps one mod is unwrapped to that mod.
    /// </summary>
    /// <remarks>
    /// The Mods tab calls this when it sees one (a pack dropped into the folder, or added). Minutes for a big pack, so it
    /// runs off the window's thread and says how far it is.
    /// </remarks>
    public async Task<object> unpack_packs()
    {
        var made = new List<object>();
        var problems = new List<string>();
        if (!await _unpacking.WaitAsync(0)) return new { ok = true, busy = true, made, problems };
        try
        {
            foreach (var zip in PackZipsWaiting())
            {
                var fn = Path.GetFileName(zip);
                var stamp = Stamp(zip);
                try
                {
                    Host?.Status($"Unpacking {Path.GetFileNameWithoutExtension(zip)}…");
                    var r = await Task.Run(() => ModPacks.Unpack(zip, ModsDir, null, null, s => Host?.Status(s)));
                    // where it came from goes with it
                    var links = LoadGbLinks();
                    if (links.Remove(fn, out var l)) { links[r.Id] = l; SaveGbLinks(links); _gbLinks = links; }
                    if (!ModPacks.Recycle(zip))
                        try { File.Move(zip, zip + ".unpacked", overwrite: true); } catch { }
                    if (File.Exists(zip)) lock (_unpackedOnce) _unpackedOnce.Add(stamp);
                    int adopted = r.Pack ? AdoptLoose(r.Id) : 0;
                    made.Add(new { id = r.Id, pack = r.Pack, mods = r.Mods, name = r.Name, adopted });
                }
                catch (Exception e)
                {
                    lock (_unpackedOnce) _unpackedOnce.Add(stamp);
                    problems.Add($"{fn}: {e.Message}");
                }
            }
        }
        finally { _unpacking.Release(); }
        return new { ok = problems.Count == 0, made, problems };
    }

    /// <summary>
    /// The pack's mods that were in mods/ already, on their own: the same pack installed by hand, its mods copied out (its
    /// readme said to). Each such copy -- the same name, byte for byte the same -- becomes the pack's: on if it was on, in
    /// the same place in the order, worn as it was in the Inventory. The loose copies go to the Recycle Bin together, in
    /// one folder.
    /// </summary>
    /// <returns>How many it took over.</returns>
    /// <remarks>Without this, every one of them is in the list twice (the author's mods/ had 257 of the Weapons and Skins pack's).</remarks>
    int AdoptLoose(string packId)
    {
        try
        {
            if (ModPath(packId) is not { } dir || !Directory.Exists(dir)) return 0;
            var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var inPack in ModPacks.ModsIn(dir))
            {
                var fn = Path.GetFileName(inPack);
                var loose = Path.Combine(ModsDir, fn);
                if (!File.Exists(loose) || new FileInfo(loose).Length != new FileInfo(inPack).Length) continue;
                using (var a = File.OpenRead(loose)) using (var b = File.OpenRead(inPack))
                    if (!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b))) continue;
                moved[fn] = ModId(inPack);
            }
            if (moved.Count == 0) return 0;

            // on, in the same places
            var cfg = LoadConfig();
            if (cfg["enabled_mods"] is JsonArray on)
                cfg["enabled_mods"] = new JsonArray([.. on.Select(x => (JsonNode)(moved.GetValueOrDefault(x?.ToString() ?? "") ?? x?.ToString() ?? ""))]);
            SaveConfig(cfg);
            // worn as before
            try { Wardrobe.Rekey(moved); } catch (Exception e) { LaunchLog("the Inventory could not follow the pack's mods: " + e.Message); }
            // where they came from, and a yes to their code
            var links = LoadGbLinks();
            bool linked = false;
            foreach (var (from, to) in moved) if (links.Remove(from, out var l)) { links[to] = l; linked = true; }
            if (linked) { SaveGbLinks(links); _gbLinks = links; }
            var allowed = CodeMods.Allowed(AppDir);
            foreach (var (from, to) in moved.Where(m => allowed.Contains(m.Key)))
            {
                CodeMods.SetAllowed(AppDir, from, false);
                CodeMods.SetAllowed(AppDir, to, true);
            }

            // the loose copies: into one folder, and that into the Recycle Bin (one thing to restore, if wanted)
            var aside = Path.Combine(ModsDir, $".loose copies of {Path.GetFileName(dir)} {DateTime.Now:yyyy-MM-dd HH-mm-ss}");
            Directory.CreateDirectory(aside);
            foreach (var fn in moved.Keys)
                try { File.Move(Path.Combine(ModsDir, fn), Path.Combine(aside, fn)); } catch { }
            if (!ModPacks.Recycle(aside)) LaunchLog($"the loose copies could not go to the Recycle Bin: they are in {aside}");
            return moved.Count;
        }
        catch (Exception e) { LaunchLog("the pack's loose copies could not be taken over: " + e.Message); return 0; }
    }

    public object mods_sig()
    {
        var sb = new StringBuilder();
        foreach (var p in ModFiles())
            sb.Append(ModId(p)).Append(':').Append(new FileInfo(p).Length).Append('|');
        // (a pack zip dropped in is no mod, but it changes the folder: it is to be unpacked)
        foreach (var p in PackZipsWaiting()) sb.Append("pack:").Append(Path.GetFileName(p)).Append('|');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())), 0, 8);
    }

    /// <summary>Copy a mod file into mods/ (a dragged-in file): a pack zip too, which is then unpacked.</summary>
    /// <remarks>⚠ COPIED, NOT READ INTO MEMORY: add_mod takes the bytes as base64, and a pack is hundreds of MB.</remarks>
    public object add_mod_file(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path)) return new { ok = false, error = "that file is not there" };
            var safe = Path.GetFileName(path);
            if (!safe.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                !safe.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase))
                return new { ok = false, error = "only .zip or .tpf mods can be added" };
            Directory.CreateDirectory(ModsDir);
            File.Copy(path, Path.Combine(ModsDir, safe), overwrite: true);
            return new { ok = true, filename = safe, pack = ModPacks.Waits(Path.Combine(ModsDir, safe)) };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    public object add_mod(string? filename, string? b64)
    {
        try
        {
            var safe = Path.GetFileName((filename ?? "").Trim());
            if (!safe.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                !safe.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase))
                return new { ok = false, error = "only .zip or .tpf mods can be added" };
            var raw = (b64 ?? "").Contains(',') ? (b64 ?? "").Split(',', 2)[1] : (b64 ?? "");
            Directory.CreateDirectory(ModsDir);
            File.WriteAllBytes(Path.Combine(ModsDir, safe), Convert.FromBase64String(raw));
            return new { ok = true, filename = safe };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }


    // ── which installed mods came from Browse ────────────────────────────────────────────────

    /// <summary>
    /// <c>gamebanana_links.json</c>: installed filename -> the submission it came from.
    /// </summary>
    /// <remarks>
    /// This is the only record connecting a file in mods/ to a GameBanana submission, and it earns
    /// its keep twice: Browse uses it to show a mod as already installed (and so to offer Delete
    /// instead of Install), and the Mods tab uses it to credit the author and link back to the
    /// page. Without it Browse offers Install forever, however many times you install.
    /// <para>
    /// ⚠ IT IS USER DATA. It lives beside config.json and the updater refuses to touch it, so it
    /// survives a launcher update - the mods it describes do too.
    /// </para>
    /// </remarks>
    sealed class GbLink
    {
        public int id { get; set; }
        public string profile_url { get; set; } = "";
        public string name { get; set; } = "";
        public string author { get; set; } = "";
        public string submitter_url { get; set; } = "";
        /// <summary>Which of the submission's files it was, and when GameBanana got it: what an update check compares.</summary>
        public long file_id { get; set; }
        public long file_date { get; set; }
    }

    static Dictionary<string, GbLink> _gbLinks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How many textures a .tpf replaces, for the mod's description.
    /// </summary>
    /// <remarks>
    /// Cached by path, size and write time: decoding a .tpf means decrypting and inflating every
    /// entry in it, which is far too much to repeat for each mod on every listing.
    /// </remarks>
    static readonly Dictionary<string, int> _tpfCount = [];

    static int TpfTargetCount(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return 0;
            var key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            lock (_tpfCount)
            {
                if (_tpfCount.TryGetValue(key, out var hit)) return hit;
                int n = MiniNinjas.Overlay.Tpf.TpfFile.Read(path).Count;
                _tpfCount[key] = n;
                return n;
            }
        }
        catch { return 0; }
    }

    static string GbLinksPath => Path.Combine(AppDir, "gamebanana_links.json");

    static Dictionary<string, GbLink> LoadGbLinks()
    {
        try
        {
            if (!File.Exists(GbLinksPath)) return new(StringComparer.OrdinalIgnoreCase);
            var node = JsonNode.Parse(File.ReadAllText(GbLinksPath)) as JsonObject;
            var outv = new Dictionary<string, GbLink>(StringComparer.OrdinalIgnoreCase);
            if (node is null) return outv;
            foreach (var kv in node)
            {
                if (kv.Value is not JsonObject o) continue;
                outv[kv.Key] = new GbLink
                {
                    id = (o["id"] as JsonValue)?.TryGetValue<int>(out var i) == true ? i : 0,
                    profile_url = o["profile_url"]?.ToString() ?? "",
                    name = o["name"]?.ToString() ?? "",
                    author = o["author"]?.ToString() ?? "",
                    submitter_url = o["submitter_url"]?.ToString() ?? "",
                    file_id = (o["file_id"] as JsonValue)?.TryGetValue<long>(out var fi) == true ? fi : 0,
                    file_date = (o["file_date"] as JsonValue)?.TryGetValue<long>(out var fd) == true ? fd : 0,
                };
            }
            return outv;
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    static void SaveGbLinks(Dictionary<string, GbLink> links)
    {
        try
        {
            var o = new JsonObject();
            foreach (var kv in links)
                o[kv.Key] = new JsonObject
                {
                    ["id"] = kv.Value.id,
                    ["profile_url"] = kv.Value.profile_url,
                    ["name"] = kv.Value.name,
                    ["author"] = kv.Value.author,
                    ["submitter_url"] = kv.Value.submitter_url,
                    ["file_id"] = kv.Value.file_id,
                    ["file_date"] = kv.Value.file_date,
                };
            File.WriteAllText(GbLinksPath, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public object delete_mod(string? filename)
    {
        try
        {
            var fn = (filename ?? "").Trim();
            if (ModPath(fn) is not { } p) return new { ok = false, error = "no such mod" };
            var links = LoadGbLinks();
            // ⚠ A PACK ("Pack/", its folder): the whole folder, into the Recycle Bin -- hundreds of mods, maybe some of
            // the person's own put in by hand, are worth a way back
            if (Directory.Exists(p))
            {
                if (!ModPacks.Recycle(p)) Directory.Delete(p, true);
                var key = ModId(p);
                var gone = links.Keys.Where(k => k.TrimEnd('/').Equals(key, StringComparison.OrdinalIgnoreCase)
                                                 || k.StartsWith(key + "/", StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var k in gone) links.Remove(k);
                if (gone.Count > 0) SaveGbLinks(links);
                return new { ok = true, pack = true };
            }
            if (File.Exists(p)) File.Delete(p);
            // ⚠ FORGET THE LINK TOO, or Browse would keep showing the mod as installed and offering
            // a Delete button for a file that is no longer there.
            if (links.Remove(fn)) SaveGbLinks(links);
            return new { ok = true };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    /// <summary>The names a mod's picture can have, most wanted first.</summary>
    /// <remarks>
    /// `gamebanana_thumb` is written in by the download; `preview` is what Mod Studio exports, so
    /// a mod you made yourself still gets a picture. Matched on the BASENAME, because a
    /// declarative mod nests its files in folders.
    /// </remarks>
    const string GbThumbPrefix = "gamebanana_thumb";
    static readonly string[] ThumbExt = [".png", ".jpg", ".jpeg", ".webp", ".gif"];

    static string? ThumbEntry(ZipArchive z)
    {
        var names = z.Entries.Select(e => e.FullName).ToList();
        var gb = names.FirstOrDefault(n => Path.GetFileName(n).StartsWith(GbThumbPrefix, StringComparison.OrdinalIgnoreCase));
        if (gb is not null) return gb;
        return names.FirstOrDefault(n =>
            Path.GetFileNameWithoutExtension(n).Equals("preview", StringComparison.OrdinalIgnoreCase) &&
            ThumbExt.Contains(Path.GetExtension(n).ToLowerInvariant()));
    }

    /// <summary>Does this mod have a picture, without reading the picture itself?</summary>
    /// <remarks>
    /// Only the zip's directory is read, so this stays cheap enough to answer for every mod in
    /// the list. A .tpf is not a zip and never carries one.
    /// </remarks>
    static bool HasThumb(string path)
    {
        // ⚠ DO NOT SKIP A TEXMOD PACK BY ITS FORMAT. A .tpf downloaded as a zip is still a zip
        // and can still hold a picture - checking IsTpf first hid the picture of every texture
        // mod in the list, including the one that came from GameBanana.
        if (File.Exists(ThumbCachePath(ModId(path)))) return true;
        try
        {
            using var z = ZipFile.OpenRead(path);
            return ThumbEntry(z) is not null;
        }
        catch { return false; }   // a bare .tpf is not a zip: nothing to look inside
    }

    /// <summary>Where a picture goes when the mod file itself cannot hold one.</summary>
    /// <remarks>
    /// A bare .tpf is XOR-obfuscated, not an archive, so a downloaded texture pack has nowhere to
    /// keep its thumbnail. Without this it would be fetched again on every start.
    /// </remarks>
    static string ThumbCachePath(string filename) =>
        Path.Combine(AppDir, "cache", "thumbs", filename + ".img");

    static string ThumbDataUri(string entry, byte[] raw)
    {
        var mime = Path.GetExtension(entry).ToLowerInvariant() switch
        {
            ".png" => "png",
            ".gif" => "gif",
            ".webp" => "webp",
            _ => "jpeg",
        };
        return "data:image/" + mime + ";base64," + Convert.ToBase64String(raw);
    }

    /// <summary>One mod's picture, as a data URI.</summary>
    /// <remarks>
    /// A mod downloaded before the picture was stored at install time has none inside it, so the
    /// first time its row is drawn the picture is fetched and written INTO the zip. That happens
    /// once per mod ever; after that this is a local read. A failure is silent and simply means
    /// no picture — nothing about a mod depends on having one.
    /// </remarks>
    public async Task<object> get_mod_thumb(string? filename)
    {
        var fn = (filename ?? "").Trim();
        if (fn.Length == 0) return new { ok = false };
        var path = ModPath(fn);
        if (path is null || !File.Exists(path)) return new { ok = false, error = "no such mod" };

        try
        {
            using (var z = ZipFile.OpenRead(path))
            {
                if (ThumbEntry(z) is { } entry)
                {
                    using var ms = new MemoryStream();
                    using (var st = z.GetEntry(entry)!.Open()) st.CopyTo(ms);
                    return new { ok = true, data_uri = ThumbDataUri(entry, ms.ToArray()) };
                }
            }
        }
        catch { }   // not an archive (a bare .tpf), or unreadable: fall through

        var cached = ThumbCachePath(fn);
        if (File.Exists(cached))
            try { return new { ok = true, data_uri = ThumbDataUri(".jpg", File.ReadAllBytes(cached)) }; }
            catch { }

        // nothing inside: if we know where it came from, ask GameBanana once and keep the answer
        //
        // ⚠ READ THE LINKS FILE, DON'T TRUST THE CACHED COPY. _gbLinks is only filled when the
        // mod list is built, so anything calling this first - a script, a dump - would see no
        // links at all and conclude the mod never came from anywhere.
        if (_gbLinks.Count == 0) _gbLinks = LoadGbLinks();
        var link = _gbLinks.GetValueOrDefault(fn);
        if (link is null || link.id <= 0) return new { ok = false, error = "no picture inside, and this mod is not recorded as a download" };
        var (got, why) = await FetchGbThumb(link.id);
        if (got is null) return new { ok = false, error = why };
        var (ext, raw) = got.Value;
        try
        {
            using var zw = ZipFile.Open(path, ZipArchiveMode.Update);
            var e = zw.CreateEntry(GbThumbPrefix + ext);
            using var dst = e.Open();
            dst.Write(raw, 0, raw.Length);
        }
        catch
        {
            // not an archive: keep it beside the launcher instead, so this is still asked once
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ThumbCachePath(fn))!);
                File.WriteAllBytes(ThumbCachePath(fn), raw);
            }
            catch { }
        }
        return new { ok = true, data_uri = ThumbDataUri(ext, raw) };
    }

    /// <summary>A submission's own thumbnail image: (extension, bytes), or null.</summary>
    static async Task<((string Ext, byte[] Raw)? Shot, string Why)> FetchGbThumb(int modId)
    {
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{GameBananaApi}/Mod/{modId}/ProfilePage");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return await FetchGbThumb(doc.RootElement);
        }
        catch (Exception e) { return (null, "GameBanana could not be reached: " + e.Message); }
    }

    static async Task<((string Ext, byte[] Raw)? Shot, string Why)> FetchGbThumb(JsonElement profile)
    {
        try
        {
            if (!profile.TryGetProperty("_aPreviewMedia", out var pm) ||
                !pm.TryGetProperty("_aImages", out var imgs) ||
                imgs.ValueKind != JsonValueKind.Array || imgs.GetArrayLength() == 0)
                return (null, "the submission has no preview image");

            var im = imgs[0];
            static string? S(JsonElement e, string k) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) &&
                v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var baseUrl = S(im, "_sBaseUrl");
            var file = S(im, "_sFile220") ?? S(im, "_sFile100") ?? S(im, "_sFile");
            if (baseUrl is null || file is null) return (null, "the preview image has no address");

            var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/" + file);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            var raw = await resp.Content.ReadAsByteArrayAsync();
            if (raw.Length == 0) return (null, "the preview image was empty");
            var ext = Path.GetExtension(file).ToLowerInvariant();
            return ((ThumbExt.Contains(ext) ? ext : ".jpg", raw), "");
        }
        catch (Exception e) { return (null, "the preview image did not download: " + e.Message); }
    }
    public object get_mod_console(string? filename) => new { ok = true, has = false, enabled = false, text = "" };
    public object set_mod_console(string? filename, string? text, bool enabled = false) => new { ok = true };
    public object delete_mod_bake(string? filename) => new { ok = true };
    public object bake_mod(string? filename) => new { ok = false, error = "pre-baking is not needed in this launcher: mods are compiled once and cached automatically" };

    // ── launch: compile, deliver, then hand off to the hook worker ──────────────────────────
    public async Task<object> launch(string? gamePath, string[]? modPaths, string? installHash, JsonNode? shader, string? mode = null)
    {
        try
        {
            if (!IsGame(gamePath)) return Fail("that folder has no ninja.exe in it");
            // ⚠ VANILLA (the arrow beside Launch): no mod at all, whatever the caller passed. VANILLA++ gets the mods
            // that are on only for what the Inventory wears of them (Prepare -> Wardrobe.ForLaunch skinsOnly)
            _mode = mode is ("vanilla" or "vanillapp") ? mode : "modded";
            if (_mode == "vanilla") modPaths = [];
            BeginLaunchLog(gamePath!, modPaths);
            LaunchLog("playing " + _mode + (_mode == "modded" ? $" (the Snowballs mod {(SnowballsMod() ? "on" : "off")}, Vanilla Enhanced {(EnhancedMod() ? "on" : "off")}, "
                                                                + $"Flask of Strength {(FlaskStrengthMod() ? "on" : "off")}, Flask of Speed {(FlaskSpeedMod() ? "on" : "off")}, "
                                                                + $"Flask of Ki {(FlaskKiMod() ? "on" : "off")}, Flask of Iron Skin {(FlaskIronMod() ? "on" : "off")}, Shadow Step {(ShadowStepMod() ? "on" : "off")})"
                                          : _mode == "vanillapp" ? " (with what the Inventory wears)" : ""));

            // ⚠ A RUNNING GAME HOLDS THE LEVEL ARCHIVES OPEN. Rewriting them then fails with
            // "Access to the path is denied", once per archive, which says nothing about the real
            // cause. The game is never killed here — it is the player's window, and closing it is
            // their call; this just refuses early and says what to do.
            var running = RunningFromModdedGame();
            if (running.Count > 0)
                return Fail($"Mini Ninjas is already running ({running.Count} window(s)) and is holding " +
                            "the level files open. Close the game, then press Launch again.");

            // what the Inventory changed while the last game ran (LiveLooks) is in the level files from now on
            LiveLooks.Clear(ModdedGame, LaunchLog);
            _delivered = null;
            try { File.Delete(LaunchedPath); } catch { }

            var prep = await Prepare(gamePath!, modPaths, atLaunch: true);
            var (composed, liveTextureMods) = (prep.Composed, prep.LiveTextureMods);

            // ⚠ the game copy is mirrored from the install, as before, so the player's own
            // installation is never modded in place
            Say(File.Exists(Path.Combine(ModdedGame, "ninja.exe")) ? "Updating the game files…"
                : "Copying the game — only the first time, it can take a few minutes…");
            var state = DeliveryState.Load(StatePath);

            // ⚠ MOD STUDIO'S BUILD & PLAY LEVELS ARE IN THE GAME ONLY FOR THE LAUNCH BUILD & PLAY
            // MAKES (the author 2026-12-08: "they arent supposed too just be in the game"). The studio records
            // what it put in (MiniNinjas.Studio.IO.PlayStage); a plain Launch takes it all out first.
            // Anything this launcher delivered itself stays, whatever the record says.
            int studioGone = await Task.Run(() => MiniNinjas.Studio.IO.PlayStage.Clear(
                ModdedGame, rel => state.ArchiveFingerprints.ContainsKey(rel)));
            if (studioGone > 0)
                Say($"Took out {studioGone} Mod Studio Build & Play level(s): they are only in the game when Build & Play starts it.");

            // new sounds a launch that was cut short left half in: undone first, or the files come from the game again
            SoundSwap.Recover(ModdedGame, state, LaunchLog);
            var (copied, invalidated) = await Task.Run(() => GameMirror.Sync(gamePath!, ModdedGame, state, CopyProgress()));
            if (invalidated > 0)
                Say($"{invalidated} file(s) were refreshed from the game and will be re-patched.");
            var deliverer = new FileDeliverer(gamePath!, ModdedGame);
            var plan = await Task.Run(() => deliverer.Apply(composed, state, s => Say(s)));
            state.Save(StatePath);
            // the game's sounds a mod has new ones for (SoundSwap): after the deliverer, so that a level a mod brings has them too.
            // A sound that cannot go in is said, and the game starts all the same.
            try
            {
                var soundNotes = await Task.Run(() => SoundSwap.Apply(gamePath!, ModdedGame, composed, state, () => state.Save(StatePath), LaunchLog));
                foreach (var n in soundNotes) Say("note: " + n);
            }
            catch (Exception e) { Say("note: the new sounds could not all be put in: " + Explain(e)); }
            state.Save(StatePath);
            Say(plan.Touches == 0 ? "Already up to date." : $"Updated {plan.Touches} file(s).");
            await Task.Run(() => LiveStart(gamePath!, prep));

            // ⚠ ninja.exe GOES IN AS IT SHIPPED: a byte an older launcher changed breaks its signature,
            // and Smart App Control then refuses to start it (see Fixes). Only OUR copy is put back.
            KeepFixChoices();
            var exeState = await Task.Run(() => Fixes.Restore(Path.Combine(ModdedGame, "ninja.exe")));
            LaunchLog("ninja.exe: " + exeState);
            WriteFixList();

            // ⚠ THE MENU IS REBUILT EVERY LAUNCH, INCLUDING WHEN NOTHING IS ENABLED. The levels
            // are delivered as files, but reaching them needs a button in the game's own menu - and
            // a menu left patched from an earlier run lists levels no enabled mod provides. It is
            // always rebuilt from the pristine copy, so "no level mods enabled" restores the
            // shipped menu rather than leaving a stale one.
            // ⚠ ONE SWITCH PER BUTTON. They are separate features that happen to share a file,
            // and the Servers one defaults ON the way the levels one does.
            var sh = LoadConfig()["shader"] as JsonObject;
            bool Switch(string key) => sh?[key] is not JsonValue v
                                       || !v.TryGetValue<bool>(out var b) || b;
            var menuNote = CustomLevelsMenu.Apply(
                ModdedGame,
                Switch("enable_custom_levels_menu"),
                (modPaths ?? []).Where(File.Exists),
                Switch("enable_servers_menu"));
            if (menuNote.Length > 0) Say(menuNote);

            // mods with code of their own (CodeMods): unpacked now, started with the game -- only those the
            // player said yes to
            var allowedCode = CodeMods.Allowed(AppDir);
            var withCode = await Task.Run(() => CodeMods.Unpack(AppDir, (modPaths ?? []).Where(File.Exists), LaunchLog));
            _codeProblems = [.. withCode.Where(m => !allowedCode.Contains(m.File)).Select(m =>
                $"{m.Name}: its code did not run, because it was never allowed. Turn the mod off and on again in Mods to allow it.")];
            _code = [.. withCode.Where(m => allowedCode.Contains(m.File))];

            Say("Starting the game…");
            // (off the UI thread: the event-log read below can take a moment)
            var problem = await Task.Run(StartGame);
            if (problem is not null) return Fail(problem);
            Host?.CallJs("window.__launchEnable && window.__launchEnable()");
            return new { ok = true };
        }
        catch (NotPortedException e) { EndLaunch(); return Fail(e.Message); }
        catch (Exception e)
        {
            var why = Explain(e) + BlockedText(_launchUtc);   // "the file contains a virus" and the like
            EndLaunch();
            return Fail(why);
        }
    }

    /// <summary>
    /// Every enabled mod compiled (from the cache when it can be), cut down to what the Inventory wears, and put
    /// together: what the game should find. Launch and the live update (<see cref="LiveUpdate"/>) both start here.
    /// </summary>
    sealed record Prepared(Composed Composed, int LiveTextureMods, ArchiveInventory Inv, List<(string Key, string Id)> Used);

    async Task<Prepared> Prepare(string gamePath, string[]? modPaths, bool atLaunch)
    {
        Say(atLaunch ? "Reading the game's levels…" : "Changing it in the game…");
        var inv = ArchiveInventory.Scan(gamePath);
        var cache = new CompileCache(CacheDir, new ModCompiler());
        // levels shipped as Mod Studio source are built here, from this game (LevelBaker.cs)
        ModCompiler.LevelBaker ??= new StudioLevelBaker(Path.Combine(AppDir, "cache", "level template"));
        // and a ninja who is dressed as somebody else in the game (Inventory)
        ModCompiler.CharacterSkins ??= (who, look, game) => Skins.CharacterSkins.Get(AppDir, game, who, look);
        ModCompiler.WeaponSkins ??= (weapon, look, game) => Skins.WeaponSkins.Get(AppDir, game, weapon, look);
        ModCompiler.ClawSkins ??= (weapon, look, game) => Skins.ClawSkins.Get(AppDir, game, weapon, look);

        var compiled = new List<ModOverrides>();
        var used = new List<string>();
        var usedIds = new List<(string, string)>();
        int liveTextureMods = 0;
        // each mod cut down to the skins of it that are worn (the Inventory)
        List<string> toBuild = [.. modPaths ?? []];
        // (Vanilla wears none: the Inventory's own skins are mods of their own here. Vanilla++ wears them, and of the
        // mods only their worn pieces)
        if (_mode != "vanilla")
            try { Wardrobe.Game = gamePath!; toBuild = await Task.Run(() => Wardrobe.ForLaunch(toBuild, skinsOnly: _mode == "vanillapp")); }
            catch (Exception e) { Say("note: the skins could not be looked up (" + e.Message + "); using the mods whole."); }
        foreach (var mp in toBuild)
        {
            if (!File.Exists(mp)) continue;

            // ⚠ A TEXMOD PACK NEVER GOES THROUGH THE INSTALL PIPELINE. It patches no game
            // file at all — it is injected live into the running game by the overlay — and a
            // bare .tpf is XOR-obfuscated rather than a zip, so ModPackage.Open THROWS on it
            // and took the whole launch down with it. That is why enabling one .tpf alongside
            // a zip appeared to work (that zip really is a zip) and adding a second broke
            // launching entirely. The enabled set reaches the overlay through
            // overlay_tpf.txt instead; see WriteTpfList.
            if (IsTpf(mp)) { liveTextureMods++; continue; }

            using var pkg = ModPackage.Open(mp);
            Say($"Preparing {pkg.Id}…");
            // (kept in memory too: an Inventory change in a running game reads the same mods again, and should be quick)
            var key = cache.KeyOf(pkg, inv);
            if (!_compiled.TryGetValue(key, out var ovr))
                _compiled[key] = ovr = await Task.Run(() => cache.Get(pkg, inv, s => Say(s.Trim())));
            compiled.Add(ovr);
            used.Add(key);
            usedIds.Add((key, pkg.Id));
        }
        if (atLaunch) try
        {
            // what is kept to make the next launch quick, less what no launch will ever want again
            var (n, bytes) = await Task.Run(() => cache.Tidy(used, [.. Wardrobe.Tidy(), .. ModFiles().Select(Path.GetFileNameWithoutExtension).OfType<string>()], inv));
            if (n > 0) Say($"Cleared out {n} old file(s) the launcher had no more use for ({bytes / 1048576.0:n0} MB).");
        }
        catch (Exception e) { LaunchLog("the old files could not be cleared out: " + e.Message); }
        if (atLaunch && liveTextureMods > 0)
            Say($"{liveTextureMods} texture pack(s) will be applied live — no files to patch.");

        // VANILLA ENHANCED and the Flask of Speed's own model, the launcher's own: first, so that a mod's changes to the same
        // files go over them; one "mod" for both (the same five files of every level)
        int ownPotions = (EnhancedOn ? OwnItems.EnhancedBits : 0) | (FlaskSpeedOn ? OwnItems.FlaskSpeed : 0);
        if (ownPotions != 0)
        {
            string what = EnhancedOn ? Potions.ModId : "Flask of Speed";
            try { compiled.Insert(0, await Task.Run(() => Potions.Overrides(inv, ownPotions, what))); }
            catch (Exception e) { Say($"note: {what} could not be put in ({e.Message})."); }
        }
        Say("Working out what changed…");
        var composed = Composer.Compose(compiled);
        if (atLaunch)
            foreach (var c in composed.Conflicts)
                Say($"note: {c.WinnerMod} overrides {c.LosesMod} on {c.Key}");
        return new Prepared(composed, liveTextureMods, inv, usedIds);
    }

    // ── the Inventory changed while the game runs ────────────────────────────────────────────
    // ⚠ NOTHING IS RELOADED AND NO FILE OF THE GAME CHANGES (the author 2026-12-13: "i dont want it too reload at all i just
    // want it too change the model live"). The overlay draws the new pieces where the game draws the old ones and paints
    // the new pictures into the ones it has (LiveLooks -> overlay_looks.bin -> overlay Tpf/LiveDraw).
    readonly object _liveLock = new();
    (string Game, string[] Mods)? _liveNext;
    bool _liveBusy;
    int _liveGen;
    /// <summary>What the last Launch put in the level files, kept for the changes made while that game runs.</summary>
    Composed? _delivered;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModOverrides> _compiled = new();

    /// <summary>What the last Launch put in the level files: the compiled mods, in order (their keys in the cache).</summary>
    // (by the mark the Launch put on the models: a list from before that is of another game)
    static string LaunchedPath => Path.Combine(AppDir, "cache", "live", $"launched.m{LiveLooks.MarkVersion}.txt");

    /// <summary>The pictures the Inventory can change: the overlay holds on to these from the moment the game loads them.</summary>
    static IEnumerable<string> LivePictures => ModCompiler.SlotTex.Values.Distinct();

    /// <summary>At Launch: remember what goes into the game, and tell the overlay which pictures to hold on to.</summary>
    void LiveStart(string gamePath, Prepared prep)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LaunchedPath)!);
            File.WriteAllLines(LaunchedPath, prep.Used.Select(u => u.Key + "|" + u.Id), new UTF8Encoding(false));
            var sw = Stopwatch.StartNew();
            var data = LiveLooks.Build(gamePath, prep.Inv.Archives, prep.Composed, prep.Composed, LivePictures,
                                       Path.Combine(AppDir, "cache"), out _, LaunchLog);
            data.Gen = _liveGen = 1;
            LiveLooks.Write(ModdedGame, data);
            _delivered = prep.Composed;
            LaunchLog($"live: {data.Watch.Count} picture(s) to hold on to ({sw.ElapsedMilliseconds} ms)");
            // and, while the game starts, what makes the first change quick (where every level's pieces are)
            _ = Task.Run(() =>
            {
                try { LiveLooks.Warm(gamePath, prep.Inv.Archives, prep.Composed, Path.Combine(AppDir, "cache"), LaunchLog); }
                catch (Exception e) { LaunchLog("live: reading ahead failed: " + e.Message); }
            });
        }
        catch (Exception e) { LaunchLog("live: the Inventory will not change in the running game: " + e.Message); }
    }

    /// <summary>
    /// The Inventory changed: when the game is running (from our copy), it changes there too (<see cref="LiveLooks"/>).
    /// Changes made while one is being worked out are done together afterwards. <paramref name="said"/> gets the
    /// outcome, or nothing when the game is not running (Launch does it then).
    /// </summary>
    public void LiveUpdate(string gamePath, string[] modPaths, Action<string> said)
    {
        lock (_liveLock) { _liveNext = (gamePath, modPaths); if (_liveBusy) return; _liveBusy = true; }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                (string Game, string[] Mods) job;
                lock (_liveLock)
                {
                    if (_liveNext is not { } next) { _liveBusy = false; return; }
                    job = next; _liveNext = null;
                }
                try { if (await LiveOnce(job.Game, job.Mods) is { } text) said(text); }
                catch (Exception e) { LaunchLog("live: " + e); said("It could not be changed in the game: " + Explain(e)); }
            }
        });
    }

    async Task<string?> LiveOnce(string gamePath, string[] modPaths)
    {
        if (!IsGame(gamePath) || !GameRunning()) return null;
        LaunchLog("--- live: the Inventory changed while the game runs ---");
        const string NextLaunch = "It changes in the game at the next Launch.";
        if (!File.Exists(LaunchedPath) || !File.Exists(Path.Combine(ModdedGame, LiveLooksFile.Name)))
        { LaunchLog("live: this game was not started by this launcher's Launch"); return NextLaunch; }

        var sw = Stopwatch.StartNew();
        // what the game has: the mods as the Launch compiled them (kept since; read back when the launcher was restarted)
        var delivered = _delivered;
        if (delivered is null)
        {
            var cache = new CompileCache(CacheDir, new ModCompiler());
            var had = new List<ModOverrides>();
            foreach (var line in File.ReadAllLines(LaunchedPath))
            {
                var bar = line.LastIndexOf('|');
                if (bar <= 0) continue;
                if (cache.Kept(line[..bar], line[(bar + 1)..]) is not { } o)
                { LaunchLog($"live: what the Launch had of {line[(bar + 1)..]} is not kept any more"); return NextLaunch; }
                had.Add(o);
            }
            _delivered = delivered = Composer.Compose(had);
        }
        var prep = await Prepare(gamePath, modPaths, atLaunch: false);
        long prepared = sw.ElapsedMilliseconds;
        int later = 0;
        var data = await Task.Run(() => LiveLooks.Build(gamePath, prep.Inv.Archives, delivered, prep.Composed, LivePictures,
                                                        Path.Combine(AppDir, "cache"), out later, LaunchLog));
        data.Gen = ++_liveGen;
        LiveLooks.Write(ModdedGame, data);
        LaunchLog($"live #{data.Gen}: {data.Meshes.Count} model piece(s), {data.Pictures.Count} picture(s), {later} for the next Launch ({prepared} ms to read the mods, {sw.ElapsedMilliseconds - prepared} ms to work it out)");
        return later == 0 ? "It is in the game." : "It is in the game -- some of it only after the next Launch.";
    }

    /// <summary>Is the game running from our copy (so that an Inventory change can go into it live)?</summary>
    public static bool GameRunning()
    {
        var all = RunningFromModdedGame();
        foreach (var p in all) p.Dispose();
        return all.Count > 0;
    }

    /// <summary>
    /// Game processes running out of our own ModdedGame copy. Matched by PATH, not by name: the
    /// player may well have the retail game open from Steam at the same time, and that one is none
    /// of our business.
    /// </summary>
    static List<Process> RunningFromModdedGame()
    {
        var outp = new List<Process>();
        foreach (var p in Process.GetProcessesByName("ninja"))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (path is not null &&
                    path.StartsWith(ModdedGame, StringComparison.OrdinalIgnoreCase)) outp.Add(p);
            }
            catch { /* a process we cannot inspect is not ours to worry about */ }
        }
        return outp;
    }

    /// <summary>Flatten an aggregate into something a person can act on.</summary>
    static string Explain(Exception e)
    {
        if (e is AggregateException agg)
        {
            var msgs = agg.InnerExceptions.Select(x => x.Message).Distinct().Take(3).ToList();
            var more = agg.InnerExceptions.Count - msgs.Count;
            return string.Join("; ", msgs) + (more > 0 ? $" (+{more} more)" : "");
        }
        return e.Message;
    }

    object Fail(string msg)
    {
        Host?.Status(msg);
        Host?.CallJs("window.__launchEnable && window.__launchEnable()");
        return new { ok = false, error = msg };
    }

    /// <summary>
    /// ⚠ The Frida runtime worker stays in Python on purpose — runtime_hooks.py and the 17k-line
    /// dev_console.js are the live reverse-engineering instrument, and freezing them into a
    /// compiled DLL would mean rebuilding to change a hook. It is launched as a subprocess, the
    /// same way the session server's CopyLauncher does it.
    /// </summary>
    /// <summary>
    /// Start the game through the Python hook worker.
    /// </summary>
    /// <remarks>
    /// ⚠ --fast-input IS NOT OPTIONAL. Without it the window takes about forty seconds while
    /// DirectInput asks every HID device its name, and it looks exactly like the game never
    /// started. It is a flag for the WORKER, not for ninja.exe, so starting the game directly
    /// cannot supply it — which is why a bare fallback is a last resort that says so.
    /// <para>
    /// ⚠ The worker is found by PATH, never by name: this launcher has the same filename as the
    /// Python one, so an "is it me?" check that compares names excludes the real worker and
    /// silently falls through to the bare path.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The Features tab, turned into hook-worker flags.
    /// </summary>
    /// <remarks>
    /// ⚠ THE TOGGLES DID NOTHING BEFORE THIS. `--run-hooks` strips its own flag and hands the rest
    /// of argv straight to runtime_hooks.py, and this launcher was passing a hardcoded string — so
    /// every switch on the Features tab wrote itself into config.json and was then thrown away.
    /// The mapping is the one the Python launcher uses, kept in step with it.
    /// </remarks>
    /// <summary>Tell the in-game console which crosshair each ninja aims with (<see cref="Skins.Crosshairs.Write"/>). Also while the game runs.</summary>
    public void WriteCrosshairs()
    {
        // (Vanilla: the game's own crosshair. Without the file the console changes none. Vanilla++ has the Inventory's)
        if (_mode == "vanilla") { try { File.Delete(Path.Combine(ModdedGame, "overlay_crosshair.txt")); } catch { } return; }
        try { Wardrobe.Crosshairs.Write(ModdedGame); }
        catch (Exception e) { LaunchLog("the crosshairs could not be written: " + e.Message); }
    }

    /// <summary>
    /// Tell the overlay which .tpf texture mods are switched on.
    /// </summary>
    /// <remarks>
    /// A plain list of paths beside the game, rather than command-line arguments: the overlay is a
    /// DLL injected into ninja.exe and never sees the launcher's argv, and the list can change
    /// between launches without touching how the injector is invoked.
    /// <para>
    /// ⚠ WRITTEN EVERY LAUNCH, EVEN WHEN EMPTY. Otherwise disabling the last .tpf mod would leave
    /// the previous run's list in place and the textures would still be replaced.
    /// </para>
    /// </remarks>
    void WriteTpfList()
    {
        try
        {
            HashSet<string> enabled = _mode == "vanilla" ? [] : (LoadConfig()["enabled_mods"] as JsonArray)?
                .Select(n => n?.ToString() ?? "").Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? [];
            // (Vanilla++: only the packs the Inventory wears as skins)
            if (_mode == "vanillapp") enabled.RemoveWhere(n => !Wardrobe.WornPack(n));
            var paths = ModFiles().Where(p => IsTpf(p) && enabled.Contains(ModId(p))).ToList();
            Directory.CreateDirectory(ModdedGame);
            File.WriteAllLines(Path.Combine(ModdedGame, "overlay_tpf.txt"), paths);
        }
        catch { }
    }

    /// <summary>
    /// What the Features tab turns into, now that there is nothing to send it to.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS USED TO BE COMMAND-LINE FLAGS FOR THE PYTHON WORKER, and the whole list has gone the
    /// same way one at a time: --nohud, --c01-followers-display and --hiro-futo were only ever in
    /// the worker (and a release never shipped it, so the switches did nothing and were taken out
    /// of the interface); --fov moved into the overlay; --two-tables never existed at all and was
    /// silently discarded by the worker's own argument parser. The last one standing was
    /// --fast-input, and the overlay does that itself — unconditionally, because a 41-second
    /// window is not a preference.
    /// <para>
    /// Kept as a diagnostic only, so `--dump` can still answer "what would this launch be", and
    /// so the one toggle that remains in config.json has somewhere to be read and reported.
    /// </para>
    /// </remarks>
    static string FeatureFlags()
    {
        var sh = LoadConfig()["shader"] as JsonObject ?? new JsonObject();
        bool On(string key, bool dflt = false)
        {
            if (sh[key] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
            return dflt;
        }
        var f = new List<string> { "overlay (C#, injected)" };
        f.Add(On("fast_input", true) ? "fast-input (in the overlay)" : "fast-input OFF in config");
        return string.Join(", ", f);
    }

    /// <summary>What a launch would consist of. Diagnostic, via --dump.</summary>
    /// <summary>
    /// Which display engine the launcher would use, and whether anything is missing.
    /// </summary>
    /// <remarks>
    /// Exposed so the About page can state it and so `--dump engine` can answer it without opening
    /// a window — the missing-engine case is precisely the one where no window appears.
    /// </remarks>
    /// <summary>
    /// Which display engine a launch would use, when there is one.
    /// </summary>
    /// <remarks>
    /// ⚠ THE BACKEND MUST NOT KNOW WHAT EDGE IS. WebViewRuntime lives with the window that needs
    /// it; a build whose interface needs no engine (Avalonia, and Linux) must not drag a WebView2
    /// package in to answer a question about itself. So the window that HAS an engine installs
    /// this at startup, and without one the honest answer is that none is needed.
    /// </remarks>
    public static Func<object>? EngineReport;

    public object engine() => EngineReport?.Invoke()
        ?? new { ok = true, source = "none", detail = "this interface needs no display engine" };

    public object hook_flags() => new { ok = true, flags = FeatureFlags() };

    // ── In-game achievement popup ─────────────────────────────────────────────────────────────
    // Done entirely here: the watcher reads the running game's memory from outside, and the toast
    // is one of our own windows drawn over it. No injection, no hook worker, and because we draw
    // it ourselves it can show the real artwork — which an in-game text overlay never could.
    AchievementWatcher? _achvWatch;

    /// <summary>On unless she has turned it off — an absent key means "never touched".</summary>
    static bool AchvPopupOn() =>
        (LoadConfig()["shader"] as JsonObject)?["enable_achievement_popup"] is not JsonValue v
        || !v.TryGetValue<bool>(out var b) || b;

    public void StartAchievementWatch()
    {
        if (!AchvPopupOn()) { StopAchievementWatch(); return; }
        if (_achvWatch is not null) return;
        // the overlay inside the game reads this file and draws the popup
        _achvWatch = new AchievementWatcher(Path.Combine(ModdedGame, "overlay_popup.txt"));
        _achvWatch.Unlocked += a =>
        {
            // ⚠ THE SOUND MUST NOT DEPEND ON THE LAUNCHER'S WINDOW. This began with
            // `if (Host is null) return;`, which guards the TOAST (it needs a parent window) but
            // was silently swallowing the sound as well. The in-game popup comes from the watcher's
            // trigger file and does not go through here at all, so whenever Host was null the
            // popup appeared with no sound - exactly the symptom. Only the toast needs Host.
            bool inGame = RunningFromModdedGame().Count > 0;
            if (inGame || Host is null)
            {
                // ⚠ with no window there is nobody to play it either; the overlay's own popup
                // carries the sound in that case. Host is checked rather than assumed.
                // the overlay draws the popup itself, so this is only the sound - and it has to
                // come from the launcher, because MCI refuses the file inside the game process
                Host?.PlayUnlockSound(AchvSoundFile(), AchvVolume());
            }
            else Host.Achievement(a, AchvIconUri(a.Enum), AchvSoundFile());
        };
        _achvWatch.Start();
    }

    public void StopAchievementWatch()
    {
        _achvWatch?.Dispose();
        _achvWatch = null;
    }

    /// <summary>
    /// How loud the unlock sound should be, 0-100.
    /// </summary>
    /// <remarks>
    /// Read from <c>shader.achv_volume</c> so it can be changed without a rebuild. ⚠ It does NOT
    /// yet follow the game's own volume slider: that value lives on ZDllSound
    /// (<c>m_fMasterVolume</c> at +20424, from the prototype PDB) and the instance has not been
    /// located in the retail build, nor is it in main.ini or identifiable in playerprofiles.bin
    /// from the saves available. Until then this is an independent level.
    /// </remarks>
    static int AchvVolume()
    {
        var sh = LoadConfig()["shader"] as JsonObject;
        if (sh?["achv_volume"] is JsonValue v && v.TryGetValue<int>(out var n)) return Math.Clamp(n, 0, 100);
        return 70;
    }

    /// <summary>The unlock sound, if one has been dropped beside the launcher.</summary>
    static string? AchvSoundFile()
    {
        // ⚠ tools/ IS WHERE A RELEASE PUTS IT. prototypes/ is a dev folder and is not part of
        // the shipped launcher (the updater refuses to write there), so without tools/ in this list
        // the unlock sound would work in the dev tree and be silently missing in every release.
        foreach (var dir in new[] { AchvIconDir, AppDir, Path.Combine(AppDir, "tools"),
                                    Path.Combine(AppDir, "prototypes") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.mp3")) return f;
            foreach (var f in Directory.EnumerateFiles(dir, "*.wav")) return f;
        }
        return null;
    }

    /// <summary>
    /// The artwork for one achievement as a <c>data:</c> URI, or null when none was dropped in.
    /// </summary>
    /// <remarks>
    /// ⚠ NOT A DECODED IMAGE. This used to hand back a System.Drawing Image and cache it, which
    /// tied the whole backend to Windows for the sake of one popup. The window decodes it with
    /// whatever image type it draws with; AchvIcons already caches the encoding work.
    /// </remarks>
    public static string? AchvIconUri(string en) =>
        AchvIcons(Achievements.Table()).GetValueOrDefault(en);

    /// <summary>The artwork for one achievement, for the build-time preview.</summary>
    public static string? PreviewIcon(string en) => AchvIconUri(en);

    /// <summary>The unlock sound, for diagnostics.</summary>
    public static string? PreviewSound() => AchvSoundFile();

    /// <summary>Fire a popup now, so the look can be checked without earning anything.</summary>
    public object achievement_test(int index = 1)
    {
        var table = Achievements.Table();
        if (index < 0 || index >= table.Count) index = 1;
        if (Host is null) return new { ok = false, error = "the launcher window is not ready yet" };
        var a = table[index];
        var uri = AchvIconUri(a.Enum);
        Host.Achievement(a, uri, AchvSoundFile());
        return new
        {
            ok = Host.LastAchievementError is null,
            shown = a.Title,
            icon = uri is not null,
            sound = Host.AchievementSoundStatus,
            watching = _achvWatch?.Status ?? "off",
            error = Host.LastAchievementError,
        };
    }

    // ── starting the game ───────────────────────────────────────────────────────────────────
    //
    // ⚠ THE LAUNCHER STARTS ninja.exe ITSELF (2026-12-09). It used to hand that to a hidden
    // tools\mninject.exe and never look back: when Windows Defender stopped either of them, the
    // button just went back to "Launch" and a player could only report "it stops working" (the author's
    // laptop). Now there is no hidden helper in between, the game is watched while it starts, and
    // anything that goes wrong is said in a box with the reason (and in "launch log.txt").
    // mninject.exe still ships: the session server and Mod Studio's Build & Play start copies with it.

    static string LaunchLogPath => Path.Combine(AppDir, "launch log.txt");
    /// <summary>There while a launch is on its way; still there at the next start = it never finished.</summary>
    static string LaunchMarker => Path.Combine(AppDir, "cache", "launching.txt");
    static readonly Lock _logLock = new();
    DateTime _launchUtc = DateTime.UtcNow;
    Task? _watching;

    /// <summary>For tests (--dump): launch, and stay until the launch has been watched to its end.</summary>
    public async Task<object> launch_and_watch(string? gamePath)
    {
        var r = await launch(gamePath, null, null, null);
        if (_watching is { } w) await w;
        return new { launch = r, log = File.Exists(LaunchLogPath) ? File.ReadAllLines(LaunchLogPath) : [] };
    }

    void LaunchLog(string msg)
    {
        try { lock (_logLock) File.AppendAllText(LaunchLogPath, $"{DateTime.Now:HH:mm:ss}  {msg}{Environment.NewLine}"); }
        catch { }
    }

    void Say(string msg) { LaunchLog(msg); Host?.Status(msg); }

    void BeginLaunchLog(string gamePath, string[]? modPaths)
    {
        _launchUtc = DateTime.UtcNow;
        try
        {
            File.WriteAllText(LaunchLogPath, $"Mini Ninjas Magic Mod Launcher {CurrentVersion}   {DateTime.Now:yyyy-MM-dd HH:mm:ss}   {Environment.OSVersion}{Environment.NewLine}");
            Directory.CreateDirectory(Path.GetDirectoryName(LaunchMarker)!);
            File.WriteAllText(LaunchMarker, _launchUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch { }
        LaunchLog("launcher in " + AppDir);
        LaunchLog("game in " + gamePath);
        LaunchLog($"{modPaths?.Length ?? 0} mod(s) on");
    }

    static void EndLaunch() { try { File.Delete(LaunchMarker); } catch { } }

    /// <summary>"Copying the game: 2.1 of 7.6 GB" -- only for a copy big enough to be waited for.</summary>
    Action<long, long> CopyProgress()
    {
        long last = -1;
        return (done, total) =>
        {
            if (total < 300L << 20) return;
            if (last >= 0 && done < total && Environment.TickCount64 - last < 250) return;
            last = Environment.TickCount64;
            Host?.Status($"Copying the game: {done / 1073741824.0:0.0} of {total / 1073741824.0:0.0} GB. " +
                         "This happens the first time, or when the game changed.");
        };
    }

    /// <summary>What Windows blocked of ours since then, as text to show; "" when nothing.</summary>
    string BlockedText(DateTime sinceUtc)
    {
        var blocks = WindowsBlocks.Since(sinceUtc, AppDir);
        if (blocks.Count == 0) return "";
        var text = "\n\nWindows blocked this:\n" + string.Join("\n", blocks);
        LaunchLog(text.Trim());
        return text;
    }

    /// <summary>For checking what would be shown: everything blocked in the last N minutes.</summary>
    public object windows_blocks(int minutes) =>
        WindowsBlocks.Since(DateTime.UtcNow.AddMinutes(-Math.Max(1, minutes)), AppDir).Select(b => b.ToString()).ToArray();

    /// <summary>
    /// The last launch never finished AND Windows blocked something of ours during it: what to show
    /// now. Null otherwise. (Defender can end the launcher itself, so it cannot always say so then.)
    /// </summary>
    public string? unfinished_launch()
    {
        try
        {
            if (!File.Exists(LaunchMarker)) return null;
            bool known = long.TryParse(File.ReadAllText(LaunchMarker), out var ticks);
            EndLaunch();
            if (!known) return null;
            var text = BlockedText(new DateTime(ticks, DateTimeKind.Utc));
            return text.Length == 0 ? null : "The last launch did not finish." + text + WhatNow(text);
        }
        catch { return null; }
    }

    /// <summary>What the in-game console is told at the start (its Options.cs).</summary>
    string OverlayArgs()
    {
        bool popups = AchvPopupOn();
        var sound = popups ? AchvSoundFile() : null;
        string looks = "";
        // a ninja dressed as another character: the other players are to see them so too (Vanilla: nobody is)
        if (_mode != "vanilla")
            try { looks = string.Join(",", Skins.CharacterSkins.All.Where(l => !l.Mobile && Wardrobe.Worn(l.Part).Id == l.Id).Select(l => l.Who + ":" + l.Key)); }
            catch { }
        if (looks.Length == 0) return popups ? sound ?? "-" : "-nopopup";
        return (!popups ? "nopopup" : sound is null ? "popups" : "snd=" + sound) + ";as=" + looks;
    }

    const string WhatToDo = "\n\nPress Copy and send this text as a report, so it can be fixed in the launcher.";

    /// <summary>
    /// The end of a box about something Windows blocked. ⚠ Smart App Control is NOT something a report gets fixed in the
    /// launcher (the author's laptop, 2026-12-15: the box said so): it refuses unsigned files it doesn't know, and Windows has no
    /// way to let in one app. Only says what it is; never tells anyone to turn their protection off.
    /// </summary>
    internal static string WhatNow(string blocked) =>
        !blocked.Contains("Smart App Control", StringComparison.Ordinal) ? WhatToDo
        : "\n\nThis PC has Windows Smart App Control on. It only lets in files that are signed or that Microsoft already knows, " +
          "and the launcher's files are not signed yet. It has no way to let in just one app, so the in-game console can't " +
          "load while Smart App Control blocks it. Nothing is wrong with your game or your mods.";

    /// <summary>
    /// Did Windows refuse our dinput8.dll? The game can't start without it, so then the game NEVER RAN, however long its
    /// process was there: Windows' own message can keep it open for as long as nobody closes it (70 s on the laptop, which a
    /// "closed within 30 s" test took for a game that had been running).
    /// </summary>
    internal static bool ConsoleRefused(bool overlay, bool came, uint code, string blocked) =>
        overlay && !came && (code is 0xC0E90002 or 0xC0000428 || blocked.Contains(@"\dinput8.dll", StringComparison.OrdinalIgnoreCase));

    /// <summary>This launch's mods with code the player allowed, and what went wrong with any of them.</summary>
    List<CodeMods.Unpacked> _code = [];
    List<string> _codeProblems = [];

    // ── mods with code: the player's yes, and Python (Fixes) ────────────────────────────────
    public object allow_code(string? filename, bool allow)
    {
        if (string.IsNullOrWhiteSpace(filename)) return Fail("no mod");
        try { CodeMods.SetAllowed(AppDir, ModPath(filename) is { } p ? ModId(p) : Path.GetFileName(filename), allow); return new { ok = true }; }
        catch (Exception e) { return Fail(e.Message); }
    }

    public object python_status() => Python.Find() is { } f
        ? new { ok = true, installed = true, version = f.Version.ToString(), exe = f.Exe }
        : new { ok = true, installed = false, version = "", exe = "" };

    /// <summary>The Fixes page's Install Python: minutes, so it is awaited off the window's thread.</summary>
    public async Task<object> install_python()
    {
        var why = await Task.Run(() => Python.Install(AppDir, Say));
        return why is null ? python_status() : Fail(why);
    }

    /// <summary>Start the game. Null when it is on its way, else what to tell the player.</summary>
    /// <remarks>
    /// ⚠ THE ACHIEVEMENT SETTING MUST NOT DECIDE WHETHER THE OVERLAY GOES IN: popups off only means
    /// no sound and no watcher ("-nopopup", see Entry.OverlayStart). The overlay is also the console
    /// and the fast-input fix, without which the window takes ~40 seconds to appear.
    /// </remarks>
    string? StartGame()
    {
        var exe = Path.Combine(ModdedGame, "ninja.exe");
        if (!File.Exists(exe))
        {
            var t = "The launcher's copy of the game has no ninja.exe in it." + BlockedText(_launchUtc) + WhatToDo;
            EndLaunch();
            return t;
        }

        // ⚠ ORDINARY PLAY IS FULLSCREEN AT THE GAME'S OWN RESOLUTION. The session server writes
        // `Window` + `Resolution 1280 720` into main.ini so two copies can share the screen; a copy of
        // that left behind would make this launch render 720p on a 1080p screen. AND the game keeps a
        // main.ini beside its saves, which is the one that actually decides.
        StripWindowMode(Path.Combine(ModdedGame, "main.ini"));
        foreach (var p2 in UserInis()) StripWindowMode(p2);
        WriteTpfList();
        WriteCrosshairs();

        // ⚠ another build of the game would die of the add-on's hooks (GameExe): it starts plain
        _exe = GameExe.Look(exe);
        LaunchLog("ninja.exe is " + _exe.What);

        // the add-on: our dinput8.dll beside the game, which the game loads itself (src/proxy)
        var dll = Path.Combine(AppDir, "tools", "MiniNinjasOverlay.dll");
        var proxy = Path.Combine(AppDir, "tools", "mn_dinput8.dll");
        string? without = !_exe.Ours ? "your ninja.exe is not the one the console is made for (the one from Steam), and the console would crash it. Mods and skins still work"
                        : !File.Exists(dll) ? "tools\\MiniNinjasOverlay.dll is missing"
                        : !File.Exists(proxy) ? "tools\\mn_dinput8.dll is missing"
                        : GameStart.PlaceProxy(proxy, ModdedGame, LaunchLog);
        if (without is not null) LaunchLog("starting without the in-game console: " + without);

        // the game's connection for mods with code (overlay Console/ModApi.cs, docs/code_mods.md)
        int apiPort = 0; string apiToken = "";
        var env = new Dictionary<string, string>
        {
            // the built-in Snowballs mod (overlay Options.SnowballsOn): Vanilla++ has it, Vanilla never, Modded as Mods says
            ["MN_SNOWBALLS"] = _mode == "vanillapp" || (_mode == "modded" && SnowballsMod()) ? "1" : "0",
            // Vanilla Enhanced: in the game too, a potion is drunk from its own model (overlay Console/PotionInHand.cs)
            ["MN_ENHANCED"] = EnhancedOn ? "1" : "0",
            // the built-in Flask of Strength and Flask of Speed mods (overlay Console/FlaskItems.cs): as the Snowballs mod
            // (the four still being tested: never in a release, TestItems)
            ["MN_FLASK_STRENGTH"] = TestItems && (_mode == "vanillapp" || (_mode == "modded" && FlaskStrengthMod())) ? "1" : "0",
            ["MN_FLASK_SPEED"] = FlaskSpeedOn ? "1" : "0",
            ["MN_FLASK_KI"] = TestItems && (_mode == "vanillapp" || (_mode == "modded" && FlaskKiMod())) ? "1" : "0",
            ["MN_FLASK_IRON"] = TestItems && (_mode == "vanillapp" || (_mode == "modded" && FlaskIronMod())) ? "1" : "0",
            ["MN_SHADOW_STEP"] = TestItems && (_mode == "vanillapp" || (_mode == "modded" && ShadowStepMod())) ? "1" : "0",
            // `screenshot` in the console writes here (overlay Console/Screenshot.cs)
            ["MN_SCREENSHOTS"] = ScreenshotsDir,
        };
        try { Directory.CreateDirectory(ScreenshotsDir); } catch { }
        // Vanilla++'s settings, run in the console as the game starts (never saved: the next launch is without them)
        if (_mode == "vanillapp") env["MN_START_COMMANDS"] = VanillaPlusCommands;
        try
        {
            apiPort = CodeMods.FreePort();
            apiToken = CodeMods.NewToken();
            env["MN_API_PORT"] = apiPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            env["MN_API_TOKEN"] = apiToken;
            if (CodeMods.DllList(_code, _codeProblems.Add) is { Length: > 0 } dlls) env["MN_MOD_DLLS"] = dlls;
        }
        catch (Exception e) { apiPort = 0; LaunchLog("no connection for mods this time: " + e.Message); }

        System.Diagnostics.Process? game;
        try
        {
            game = GameStart.Start(exe, without is null ? dll : null,
                OverlayArgs(), env);
        }
        catch (Exception e)
        {
            int code = e is System.ComponentModel.Win32Exception w ? w.NativeErrorCode : 0;
            Thread.Sleep(3000);                    // Windows writes down what it blocked a moment later
            var t = code switch
                    {
                        4551 => "Windows Smart App Control would not let the game start (error 4551).",
                        225 or 226 => $"Your antivirus would not let the game start (error {code}).",
                        _ => $"Windows would not start the game: {e.Message}" + (code != 0 ? $" (error {code})" : ""),
                    }
                    + BlockedText(_launchUtc) + WhatToDo;
            EndLaunch();
            return t;
        }
        if (game is null) { EndLaunch(); return "Windows did not start the game." + WhatToDo; }
        LaunchLog($"game started, process {game.Id}, {(without is null ? "with" : "WITHOUT")} the in-game console");
        if (_code.Count > 0)
        {
            if (without is null && apiPort > 0)
                CodeMods.EndWithGame(game.Id,
                    CodeMods.Start(_code, AppDir, ModdedGame, game.Id, apiPort, apiToken, LaunchLog, _codeProblems.Add), LaunchLog);
            else
                _codeProblems.Add("Mods with code of their own need the in-game console, which is not in the game this time.");
        }
        if (_codeProblems.Count > 0)
        {
            foreach (var cp in _codeProblems) LaunchLog(cp);
            Host?.Problem("A mod's code did not run", string.Join("\n\n", _codeProblems));
        }
        if (without is not null)
            Host?.Problem("The game started without the console",
                $"The in-game console, menus and multiplayer are not in this time, and the window may take ~40 seconds to appear.\n\nWhy: {without}."
                + (BlockedText(_launchUtc) is var why ? why + (_exe.Ours ? WhatNow(why) : WhatToDo + Details()) : ""));
        bool overlay = without is null;
        var since = _launchUtc;
        _watching = Task.Run(() => WatchStart(game, since, overlay));
        return null;
    }

    /// <summary>
    /// The first two minutes of a launch: did the game stay up, did the add-on come in, did Windows
    /// block anything. Says so when not. (On 2026-12-03 Defender acted 20 to 50 s after the start.)
    /// </summary>
    void WatchStart(System.Diagnostics.Process game, DateTime since, bool overlay)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool ended = false, asked = false;
            var log = Path.Combine(ModdedGame, "overlay.log");
            bool Came() => File.Exists(log) && File.GetLastWriteTimeUtc(log) >= since;
            while (sw.Elapsed < TimeSpan.FromSeconds(120) && !(ended = game.WaitForExit(1000)))
            {
                if (!overlay || asked || sw.Elapsed < TimeSpan.FromSeconds(20)) continue;
                asked = true;
                bool came = Came();
                LaunchLog(came ? "the in-game console is in" : "the game is running but the in-game console did NOT load");
                if (!came) Host?.Status("The game is running, but the in-game console did not load into it.");
            }
            uint code = 0;
            int ran = (int)sw.Elapsed.TotalSeconds;
            if (ended)
            {
                try { code = unchecked((uint)game.ExitCode); } catch { }
                LaunchLog($"the game closed after {ran} s (code 0x{code:X8})");
                Thread.Sleep(4000);                // Windows writes down what it blocked a moment later
            }
            else LaunchLog("still running after 2 minutes: all good");

            var blocked = BlockedText(since);
            EndLaunch();

            // ⚠ WINDOWS REFUSED OUR dinput8.dll. The game imports it, so a refused dll is a game that
            // never starts (0xC0E90002 from Smart App Control, 0xC0000428 unsigned). Better the plain
            // game than nothing: take ours away and start it without the console.
            bool refused = ConsoleRefused(overlay, Came(), code, blocked);
            if (ended && refused)
            {
                LaunchLog("Windows refused the in-game console; starting the plain game");
                bool plain = false;
                try
                {
                    GameStart.RemoveProxy(ModdedGame);
                    using var g2 = GameStart.Start(Path.Combine(ModdedGame, "ninja.exe"), null, "-");
                    plain = g2 is not null && !g2.WaitForExit(5000);
                }
                catch (Exception e) { LaunchLog("the plain game did not start either: " + e.Message); }
                LaunchLog(plain ? "the plain game is running" : "the plain game did not stay up either");
                Host?.Problem(plain ? "The game started without the console" : "Windows stopped the game",
                    (plain ? "Windows would not load the launcher's in-game console, so the game was started without it: no console, no LAN or multiplayer, and the window may take ~40 seconds to appear."
                           : "Windows would not load the launcher's in-game console, and the game did not start without it either.")
                    + blocked + WhatNow(blocked.Length > 0 || !WindowsBlocks.SmartAppControlOn() ? blocked : "Smart App Control"));
                return;
            }
            if (blocked.Length > 0)
                Host?.Problem(ended ? "Windows stopped the game" : "Windows blocked something", (ended
                    ? $"The game was closed {ran} seconds after it started."
                    : refused ? "The game could not start: Windows would not load the launcher's in-game console."
                    : "The game is running, but Windows blocked part of it.") + blocked + WhatNow(blocked));
            else if (ended && (ran < 8 || code >= 0x80000000))
                Host?.Problem("The game closed by itself", ExitReason(code, ran) + WhatToDo + Details(overlay && Came() ? log : null));
        }
        catch (Exception e) { LaunchLog("watching the game failed: " + e.Message); EndLaunch(); }
        finally { game.Dispose(); }
    }

    GameExe.Answer _exe = new(true, "not looked at");

    /// <summary>
    /// What a report needs to be of use: versions, which ninja.exe it is, and the last thing the console did in the
    /// game. (2026-12-17: a report said only "0xC0000096", and nothing in it told whose game was different, or how.)
    /// </summary>
    string Details(string? overlayLog = null)
    {
        string last = "";
        try
        {
            if (overlayLog is not null)
            {
                using var f = new FileStream(overlayLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                f.Seek(-Math.Min(f.Length, 4096), SeekOrigin.End);
                last = new StreamReader(f).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
                // (a folder of theirs can have their name in it)
                last = last.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "(home)", StringComparison.OrdinalIgnoreCase);
                if (last.Length > 160) last = last[..160];
            }
        }
        catch { }
        return $"\n\nLauncher {CurrentVersion}, {Environment.OSVersion.VersionString}\nninja.exe: {_exe.What}" + (last.Length > 0 ? $"\nLast in the game: {last}" : "");
    }

    static string ExitReason(uint code, int ran) => code switch
    {
        0xC0000135 => "Windows says a file the game needs is not on this PC, usually part of DirectX. " +
                      "Start Mini Ninjas once from Steam (Steam installs what is missing), then press Launch here again.",
        0xC0000142 => "One of the files the game needs could not start (0xC0000142). Start Mini Ninjas once from Steam, " +
                      "then press Launch here again.",
        0xC0E90002 => "Windows Smart App Control refused one of the game's files (0xC0E90002).",
        0xC0000428 => "Windows refused one of the game's files because it is not signed (0xC0000428).",
        0xC0000005 => $"The game crashed {ran} seconds after it started (0xC0000005).",
        _ => $"The game closed {ran} seconds after it started (code 0x{code:X8}). If another copy of Mini Ninjas is open, close it first.",
    };

    // ── shell helpers ───────────────────────────────────────────────────────────────────────
    public static void OpenExternal(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
    public object open_url(string? url) { if (!string.IsNullOrWhiteSpace(url)) OpenExternal(url!); return new { ok = true }; }
    public object open_mods_folder()      => OpenFolder(ModsDir);
    public object open_shaders_folder()   => OpenFolder(ShadersDir);
    public object open_changelog_folder() => OpenFolder(ChangelogDir);
    public object open_fix_tool()         => new { ok = false };
    static object OpenFolder(string p) { Directory.CreateDirectory(p); OpenExternal(p); return new { ok = true }; }

    /// <summary>
    /// The release notes, newest first, parsed out of <c>changelog/*.md</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PAGE WANTS GROUPS AND ITEMS, NOT MARKDOWN. It renders `e.groups[].items[]` with a bold
    /// lead and the rest as text; handing it a raw `body` string threw inside the renderer and the
    /// Updates tab came out EMPTY, with no error anywhere - which is exactly how this looked.
    /// The markdown is therefore parsed here, the same way the Python launcher parsed it, so the
    /// notes written for one render in the other.
    /// </remarks>
    public object changelog()
    {
        var entries = new List<object>();
        if (Directory.Exists(ChangelogDir))
        {
            var files = Directory.GetFiles(ChangelogDir, "*.md")
                .Concat(Directory.GetFiles(ChangelogDir, "*.txt"))
                .ToList();
            var parsed = new List<(string Ver, object Entry)>();
            foreach (var f in files)
            {
                try
                {
                    var groups = ParseChangelog(File.ReadAllText(f));
                    if (groups.Count == 0) continue;
                    var ver = Path.GetFileNameWithoutExtension(f);
                    parsed.Add((ver, new { version = ver, groups }));
                }
                catch { }
            }
            // ⚠ SORT NUMERICALLY. By name, "1.9" sorts above "1.10" and the newest note is not at
            // the top - the same trap the updater's own version_key exists to avoid.
            entries.AddRange(parsed
                .OrderByDescending(e => VerKey(e.Ver), Comparer<int[]>.Create(CompareParts))
                .Select(e => e.Entry));
        }
        return new { ok = true, entries, dir = ChangelogDir };
    }

    static int[] VerKey(string v)
    {
        var parts = new List<int>();
        foreach (var bit in (v ?? "").Split('.', '-', '_'))
            parts.Add(int.TryParse(bit, out var n) ? n : 0);
        return [.. parts];
    }

    static int CompareParts(int[]? a, int[]? b)
    {
        a ??= []; b ??= [];
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            int x = i < a.Length ? a[i] : 0, y = i < b.Length ? b[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    /// <summary>
    /// <c>## Heading</c> starts a group; <c>- **lead** rest</c> is an item.
    /// </summary>
    /// <remarks>
    /// A heading that is only digits and dots is skipped: a note beginning <c># 2.2</c> repeats the
    /// version the filename already carries, and it would otherwise show as an empty group.
    /// Bullets appearing before any heading still show, under a group with no name.
    /// </remarks>
    static List<object> ParseChangelog(string text)
    {
        var groups = new List<object>();
        List<object>? items = null;

        void StartGroup(string name)
        {
            items = [];
            groups.Add(new { group = name, items });
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('#'))
            {
                var name = line.TrimStart('#').Trim();
                if (name.Length > 0 && !name.Replace(".", "").All(char.IsDigit)) StartGroup(name);
                continue;
            }

            if (line[0] is not ('-' or '*')) continue;

            var body = line[1..].Trim();
            var lead = "";
            if (body.StartsWith("**"))
            {
                int end = body.IndexOf("**", 2, StringComparison.Ordinal);
                if (end > 0)
                {
                    lead = body[2..end].Trim();
                    body = body[(end + 2)..].Trim();
                }
            }
            if (items is null) StartGroup("");
            items.Add(new { lead, text = body });
        }
        return groups;
    }

    // ── not ported yet: shaped so the page degrades instead of throwing ──────────────────────
    // Each returns the fields the interface reads, with nothing in them. These are the remaining
    // work, and they are listed in docs/launcher_speed.md.
    /// <summary>
    /// The shading presets, for the Shaders tab.
    /// </summary>
    /// <remarks>
    /// Read from <c>globalUserSaveFile</c>'s <c>entity_presets</c>, which is where the in-game
    /// shading panel saves them — so a preset made with the panel appears here on Refresh, and one
    /// made by the Python console appears too.
    /// <para>
    /// ⚠ THIS IS NOT THE FULL shaders/ STORE. The Python launcher also keeps one zip per preset in
    /// `shaders/` with preview images and GameBanana metadata; that is a separate feature and is
    /// still unimplemented. The page copes: it reads values from `p.values ?? p`, and a preset with
    /// no author or `gb` block simply shows no byline and counts as local.
    /// </para>
    /// </remarks>
    public object shader_presets(bool force = false)
    {
        var presets = new JsonObject();
        var names = new List<string>();
        try
        {
            var save = UserSaveJson();
            if (save?["entity_presets"] is JsonObject all)
                foreach (var kv in all)
                {
                    if (kv.Value is not JsonObject vals) continue;
                    var copy = new JsonObject();
                    foreach (var v in vals)
                        if (v.Value is JsonValue jv && jv.TryGetValue<double>(out var d))
                            copy[v.Key] = d;
                    // the page reads values from `p.values ?? p`, so wrapping lets the credit ride
                    // alongside without the in-game panel ever seeing it
                    var row = new JsonObject { ["values"] = copy };
                    if (save["entity_preset_authors"] is JsonObject auth
                        && auth[kv.Key] is JsonObject c)
                    {
                        row["author"] = (c["author"] as JsonValue)?.ToString() ?? "";
                        row["modified_by"] = (c["modified_by"] as JsonValue)?.ToString() ?? "";
                        var src = (c["source"] as JsonValue)?.ToString() ?? "";
                        if (src.Length > 0) row["source"] = src;
                    }
                    presets[kv.Key] = row;
                    names.Add(kv.Key);
                }
        }
        catch { }
        names.Sort(StringComparer.OrdinalIgnoreCase);

        string? active = null;
        try
        {
            if (UserSaveJson()?["entity_preset_active"] is JsonValue av &&
                av.TryGetValue<string>(out var a) && a.Length > 0 && a != "null") active = a;
        }
        catch { }

        return new
        {
            ok = true, presets, names, active,
            me = (LoadConfig()["author_name"] as JsonValue)?.ToString() ?? "",
        };
    }

    /// <summary>
    /// The console's own save file, shared with the in-game overlay.
    /// </summary>
    /// <remarks>
    /// ⚠ READ IT FRESH EVERY TIME. The overlay writes it while the game runs, so a cached copy
    /// would make Refresh show whatever was there when the launcher started — which is exactly the
    /// "I saved a preset and it is not in the list" case.
    /// </remarks>
    static JsonObject? UserSaveJson()
    {
        try
        {
            var p = Path.Combine(AppDir, "globalUserSaveFile");
            return File.Exists(p) ? JsonNode.Parse(File.ReadAllText(p)) as JsonObject : null;
        }
        catch { return null; }
    }

    /// <summary>Remove a preset from the shared save file.</summary>
    public object delete_shader_preset(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return new { ok = false, error = "no preset named" };
        try
        {
            var save = UserSaveJson() ?? [];
            if (save["entity_presets"] is not JsonObject all || !all.ContainsKey(id))
                return new { ok = false, error = $"no preset called \"{id}\"" };
            all.Remove(id);
            if (save["entity_preset_active"]?.ToString() == id) save["entity_preset_active"] = null;
            SaveUserSaveJson(save);
            return new { ok = true };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    /// <summary>
    /// Select a preset.
    /// </summary>
    /// <remarks>
    /// ⚠ IT APPLIES ON THE NEXT LAUNCH, not instantly. The overlay reads the active preset when it
    /// starts; there is no channel for telling a running game to change it, so saying otherwise
    /// would be a lie. Selecting it while the game runs still records the choice.
    /// </remarks>
    public object set_shader_preset(string? id)
    {
        try
        {
            var save = UserSaveJson() ?? [];
            save["entity_preset_active"] = string.IsNullOrWhiteSpace(id) ? null : id;
            if (!string.IsNullOrWhiteSpace(id)) save["shading_on"] = true;
            SaveUserSaveJson(save);
            return new { ok = true };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    static void SaveUserSaveJson(JsonObject o)
    {
        var p = Path.Combine(AppDir, "globalUserSaveFile");
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, p, overwrite: true);
    }
    /// <summary>Which presets came from which GameBanana submission.</summary>
    static Dictionary<int, List<string>> PresetsByGbId()
    {
        var outv = new Dictionary<int, List<string>>();
        try
        {
            if (UserSaveJson()?["entity_preset_authors"] is not JsonObject auth) return outv;
            if (UserSaveJson()?["entity_presets"] is not JsonObject all) return outv;
            foreach (var kv in auth)
            {
                // ⚠ ONLY A PRESET THAT IS STILL THERE COUNTS. A credit left behind for a deleted
                // preset would keep a row saying "In Shaders" with a Delete button that does
                // nothing - the same trap the mod list guards against.
                if (!all.ContainsKey(kv.Key)) continue;
                if (kv.Value is not JsonObject c) continue;
                if (c["gb_id"] is not JsonValue gv || !gv.TryGetValue<int>(out var gid) || gid <= 0) continue;
                if (!outv.TryGetValue(gid, out var list)) outv[gid] = list = [];
                list.Add(kv.Key);
            }
        }
        catch { }
        return outv;
    }

    /// <summary>Remove every preset that came from one GameBanana submission.</summary>
    public object delete_gb_presets(int id = 0)
    {
        if (id <= 0) return new { ok = false, error = "no submission named", removed = Array.Empty<string>() };
        var names = PresetsByGbId().GetValueOrDefault(id) ?? [];
        if (names.Count == 0)
            return new { ok = false, error = "none of those presets are here", removed = Array.Empty<string>() };
        try
        {
            var save = UserSaveJson() ?? [];
            var all = save["entity_presets"] as JsonObject;
            var auth = save["entity_preset_authors"] as JsonObject;
            var removed = new List<string>();
            foreach (var n in names)
            {
                if (all?.Remove(n) == true) removed.Add(n);
                auth?.Remove(n);
                if (save["entity_preset_active"]?.ToString() == n) save["entity_preset_active"] = null;
            }
            SaveUserSaveJson(save);
            return new { ok = true, removed = removed.ToArray() };
        }
        catch (Exception e) { return new { ok = false, error = e.Message, removed = Array.Empty<string>() }; }
    }
    public object preset_thumb(string? id) => new { ok = false };
    public object set_preset_image(string? id) => NotYet("shader presets");
    // ── Fixes: the byte patches are real; the DLL drops (OpenAL/DXVK) still are not ──────────
    public object fix_status(string? id)
    {
        if (id is null || !Fixes.Defs.TryGetValue(id, out var fx))
            return new { ok = true, kind = "dll", total = 0, on = 0, off = 0,
                         installed = false, enabled = false, partial = false };
        bool on = FixOn(fx.Id);
        return new
        {
            ok = true, kind = "memory", total = 1, on = on ? 1 : 0, off = on ? 0 : 1,
            installed = true, enabled = on, partial = false,
        };
    }

    /// <summary>
    /// Is this fix switched on? Kept in config.json ("fixes"); the in-game add-on does the work.
    /// </summary>
    /// <remarks>
    /// Older launchers wrote the fix into ninja.exe and read it back from there, so until the person
    /// has chosen here, finding it in either exe means they had it on.
    /// </remarks>
    static bool FixOn(string id)
    {
        if (id == "nullfix") return true;              // always on in the add-on (SquadBackPointer)
        var cfg = LoadConfig();
        if ((cfg["fixes"] as JsonObject)?[id] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return Fixes.Defs.TryGetValue(id, out var fx) &&
               Fixes.TargetDirs(cfg["game_path"]?.ToString(), ModdedGame)
                    .Any(d => Fixes.State(Path.Combine(d, fx.File), fx.Patches) == "on");
    }

    static void SetFix(string id, bool on)
    {
        var cfg = LoadConfig();
        if (cfg["fixes"] is not JsonObject f) { f = []; cfg["fixes"] = f; }
        f[id] = on;
        SaveConfig(cfg);
    }

    /// <summary>Write down what was on before the exe it was read from is put back as it shipped.</summary>
    void KeepFixChoices()
    {
        try
        {
            if ((LoadConfig()["fixes"] as JsonObject)?["hidfix"] is null && FixOn("hidfix")) SetFix("hidfix", true);
        }
        catch { }
    }

    /// <summary>Tell the in-game add-on which fixes to make in memory (Console/HidFix.cs).</summary>
    static void WriteFixList()
    {
        try
        {
            if (Directory.Exists(ModdedGame))
                File.WriteAllLines(Path.Combine(ModdedGame, "overlay_fixes.txt"), FixOn("hidfix") ? ["hidfix"] : []);
        }
        catch { }
    }

    public object set_fix_enabled(string? id, bool on)
    {
        if (id is null || !Fixes.Defs.TryGetValue(id, out var fx)) return NotYet("that fix");
        try { SetFix(fx.Id, on); WriteFixList(); }
        catch (Exception e) { return new { ok = false, error = "could not save that: " + e.Message }; }
        return new { ok = true, changed = 1 };
    }

    // a byte patch has nothing to download or delete; the UI only shows install/uninstall for DLLs
    public object install_fix(string? id) =>
        Fixes.Defs.ContainsKey(id ?? "") ? new { ok = true, changed = 0 } : NotYet("the Fixes tab");
    public object uninstall_fix(string? id) =>
        Fixes.Defs.ContainsKey(id ?? "") ? new { ok = true, changed = 0 } : NotYet("the Fixes tab");
    // ── Achievements ──────────────────────────────────────────────────────────────────────────
    // Read straight out of the player profile. The PC build never shipped a UI for these, but it
    // kept the console table and the game still records it, so this reports real progress rather
    // than a list the launcher keeps itself.
    public object achievements(int slot = -1)
    {
        var (list, path, note, slots, chosen) = Achievements.Read(slot < 0 ? null : slot);
        var icons = AchvIcons(list);
        return new
        {
            ok = true,
            note,
            save = path,
            icon_dir = AchvIconDir,
            icons_found = icons.Count,
            slot = chosen,
            slots = slots.Select(s => new
            {
                s.Index, s.Name, s.Empty, s.Earned,
                played = s.Played?.ToString("yyyy-MM-dd HH:mm"),
            }).ToArray(),
            earned = list.Count(a => a.Earned && a.Enum != "ePLATINUM"),
            total = list.Count(a => a.Enum != "ePLATINUM"),
            items = list.Select(a => new
            {
                a.Index, name = a.Enum, a.Title, a.Tier, a.Desc, a.Glyph, a.Earned, a.Have, a.Need,
                icon = icons.GetValueOrDefault(a.Enum),
            }).ToArray(),
        };
    }

    /// <summary>
    /// Real achievement artwork, if any has been dropped in, as data URIs keyed by enum name.
    /// </summary>
    /// <remarks>
    /// The PC game ships NO achievement art — the console icons were hosted by Xbox Live and PSN,
    /// and frontend.TEX holds only level props. So the tab draws its own badges, and this is the
    /// override: any image in <c>achievements/</c> beside the exe is used instead, with no code
    /// change. Keeping the files loose rather than bundling them is also what lets artwork we
    /// cannot redistribute be added by whoever owns a copy of it.
    /// <para>
    /// Three names are accepted: the enum (<c>eOFFYOUGO.jpg</c>), the index (<c>01.jpg</c>), or
    /// the achievement's TITLE — because that is what a browser calls a saved image, and making
    /// someone rename 35 files by hand is the kind of friction that stops them bothering. Titles
    /// are compared with case and punctuation stripped, so "Off You go", "Crash landing",
    /// "Now You See Me ...." and "Stop! Futo Time!" all land without special casing.
    /// </para>
    /// </remarks>
    // The artwork never changes between refreshes, but base64-encoding 35 files does show up once
    // the tab starts polling. Cached against a cheap stamp of the folder so a re-read after the
    // game saves costs nothing extra.
    static (string Stamp, Dictionary<string, string> Map)? _iconCache;

    static string AchvIconStamp()
    {
        if (!Directory.Exists(AchvIconDir)) return "-";
        long n = 0, bytes = 0, newest = 0;
        foreach (var f in Directory.EnumerateFiles(AchvIconDir))
        {
            var fi = new FileInfo(f);
            n++; bytes += fi.Length;
            newest = Math.Max(newest, fi.LastWriteTimeUtc.Ticks);
        }
        return $"{n}:{bytes}:{newest}";
    }

    static Dictionary<string, string> AchvIcons(List<Achv> list)
    {
        var stamp = AchvIconStamp();
        if (_iconCache is { } c && c.Stamp == stamp) return c.Map;
        var map = BuildAchvIcons(list);
        _iconCache = (stamp, map);
        return map;
    }

    static Dictionary<string, string> BuildAchvIcons(List<Achv> list)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(AchvIconDir)) return map;

        var byIndex = list.ToDictionary(a => a.Index, a => a.Enum);
        var byEnum = list.Select(a => a.Enum).ToHashSet(StringComparer.Ordinal);
        var byTitle = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in list) byTitle[NormName(a.Title)] = a.Enum;
        // spellings the tracker sites use that stripping punctuation alone will not reconcile
        byTitle["silentninja"] = "eSILENTNINJA";
        byTitle["silentassassinninja"] = "eSILENTNINJA";
        byTitle["beatwithme"] = "eBEARWITHME";      // one tracker ships this typo
        foreach (var who in new[] { "TORA", "SHUN", "SUZUME", "KUNOICHI" })
            byTitle["freed" + who.ToLowerInvariant()] = "eFREED" + who;

        foreach (var f in Directory.EnumerateFiles(AchvIconDir))
        {
            string? mime = Path.GetExtension(f).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                _ => null,
            };
            if (mime is null) continue;
            var stem = Path.GetFileNameWithoutExtension(f);

            string? key = null;
            if (byEnum.Contains(stem)) key = stem;
            else if (int.TryParse(stem, out var ix)) byIndex.TryGetValue(ix, out key);
            else byTitle.TryGetValue(NormName(stem), out key);
            // first match wins, so a file already named after the enum is never displaced
            if (key is null || map.ContainsKey(key)) continue;
            try { map[key] = "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(f)); }
            catch { }
        }
        return map;
    }

    /// <summary>Lowercase, letters and digits only — for comparing titles people typed or saved.</summary>
    static string NormName(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s) if (char.IsAsciiLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    /// <summary>
    /// Open the icon folder, writing a key first so the files can be matched up without guessing.
    /// </summary>
    /// <summary>
    /// A cheap stamp of the save file, for the tab to poll while it is open.
    /// </summary>
    /// <remarks>
    /// Deliberately does NOT read or parse anything: the point is that the tab can ask "has
    /// anything happened?" every couple of seconds without re-encoding 35 icons or re-scanning the
    /// profile. The full read only happens when this changes.
    /// </remarks>
    public object achievements_sig()
    {
        var p = Achievements.ProfilePath();
        if (p is null) return new { ok = true, sig = "" };
        try
        {
            var fi = new FileInfo(p);
            return new { ok = true, sig = $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" };
        }
        catch { return new { ok = true, sig = "" }; }
    }

    public object open_achievement_icons()
    {
        Directory.CreateDirectory(AchvIconDir);
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Achievement artwork for the launcher's Achievements tab.");
            sb.AppendLine();
            sb.AppendLine("The PC game ships none of its own — the console icons were hosted by");
            sb.AppendLine("Xbox Live and PSN, so they are not in the game data. Drop images in here");
            sb.AppendLine("and the tab uses them instead of the badges it draws.");
            sb.AppendLine();
            sb.AppendLine("Name each file after the achievement, or just after its number below.");
            sb.AppendLine("png / jpg / webp / gif all work. 64x64 is the native size; anything");
            sb.AppendLine("square is fine. Restart the launcher, or press Refresh, to pick them up.");
            sb.AppendLine();
            sb.AppendLine("    e.g.  eOFFYOUGO.jpg     or     01.jpg");
            sb.AppendLine();
            sb.AppendLine("  #   file name              tier      title");
            sb.AppendLine("  --  ---------------------  --------  -----------------------------");
            foreach (var a in Achievements.Read().list)
                sb.AppendLine($"  {a.Index:00}  {a.Enum,-21}  {a.Tier,-8}  {a.Title}");
            File.WriteAllText(Path.Combine(AchvIconDir, "names.txt"), sb.ToString());
        }
        catch { }
        OpenExternal(AchvIconDir);
        return new { ok = true };
    }

    public object ssao_check() => new { ok = false };
    public object ssao_set(bool on) => NotYet("the SSAO helper");
    public object check_update() => new { ok = true, has = false };
    public object update_capability() => new { ok = true, can = false };
    public object update_available() => new { ok = true, has = false, latest = "", file = "", source = "" };
    public object update_set_links(string? v = null, string? z = null, string? p = null) => NotYet("updates");
    public object update_plan_url(string? url = null) => NotYet("updates");
    public object update_plan_file() => NotYet("updates");
    public object update_apply_file() => NotYet("updates");
    public object self_update() => new { ok = true, has = false };
    const int GameBananaGameId = 16519;              // gamebanana.com/games/16519 (Mini Ninjas)
    const string GameBananaApi  = "https://gamebanana.com/apiv11";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// The Mini Ninjas submission feed from GameBanana's public API (no auth needed).
    /// </summary>
    /// <remarks>
    /// ⚠ The page reads <c>r.items</c>, not <c>r.mods</c> — returning the wrong key is why Browse
    /// showed nothing at all rather than an error.
    /// ⚠ "Tool" submissions are filtered out: the feed carries this project's own Mod Studio and
    /// Mod Launcher listings, and this panel is for finding content to install, not for
    /// rediscovering ourselves.
    /// </remarks>
    public async Task<object> gamebanana_list(bool force = false)
    {
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get,
                $"{GameBananaApi}/Game/{GameBananaGameId}/Subfeed");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

            var root = doc.RootElement;
            var records = root.ValueKind == JsonValueKind.Object &&
                          root.TryGetProperty("_aRecords", out var r) ? r : root;

            // ⚠ ONLY COUNT A LINK WHOSE FILE IS STILL THERE. A mod deleted from the folder by
            // hand would otherwise keep showing as installed, with a Delete button that does
            // nothing.
            var installedById = new Dictionary<int, string>();
            foreach (var kv in LoadGbLinks())
                if (kv.Value.id > 0 && ModPath(kv.Key) is { } ip && (File.Exists(ip) || Directory.Exists(ip)))
                    installedById[kv.Value.id] = kv.Key;

            // the same question for a shading pack, which lives in the presets store instead
            var presetsById = PresetsByGbId();
            var updates = ReadUpdates();
            var items = new List<GbItem>();
            foreach (var rec in records.EnumerateArray())
            {
                if (Str(rec, "_sModelName") != "Mod") continue;

                string? thumb = null;
                if (rec.TryGetProperty("_aPreviewMedia", out var pm) &&
                    pm.TryGetProperty("_aImages", out var imgs) &&
                    imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0)
                {
                    var im = imgs[0];
                    var fn = Str(im, "_sFile220") ?? Str(im, "_sFile100") ?? Str(im, "_sFile");
                    var bu = Str(im, "_sBaseUrl");
                    if (bu is not null && fn is not null) thumb = bu + "/" + fn;
                }

                int id = Num(rec, "_idRow") ?? 0;
                items.Add(new GbItem
                {
                    id = id,
                    name = Str(rec, "_sName"),
                    category = (rec.TryGetProperty("_aRootCategory", out var c) ? Str(c, "_sName") : null) ?? "",
                    author = rec.TryGetProperty("_aSubmitter", out var sub) ? Str(sub, "_sName") : null,
                    author_url = rec.TryGetProperty("_aSubmitter", out var sub2) ? Str(sub2, "_sProfileUrl") : null,
                    profile_url = Str(rec, "_sProfileUrl"),
                    thumb = thumb,
                    views = Num(rec, "_nViewCount"),
                    version = Str(rec, "_sVersion"),
                    has_files = rec.TryGetProperty("_bHasFiles", out var hf) && hf.ValueKind == JsonValueKind.True,
                    date_added = Num(rec, "_tsDateAdded"),
                    installed_filename = installedById.GetValueOrDefault(id),
                    update = installedById.GetValueOrDefault(id) is { } inst && updates["updates"]?[inst] is not null,
                    installed_presets = presetsById.GetValueOrDefault(id)?.ToArray() ?? [],
                });
            }
            await EnrichGbStats(items);
            return new { ok = true, items };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }

        static string? Str(JsonElement e, string k) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) &&
            v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int? Num(JsonElement e, string k) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) &&
            v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    }

    // ── a GameBanana download that is a shading preset, not a mod ────────────────────────────

    /// <summary>
    /// Shading presets out of a downloaded .zip / .mnpreset / .json, or null if it is not one.
    /// </summary>
    /// <remarks>
    /// ⚠ A ZIP ONLY COUNTS WHEN IT NAMES THE PAYLOAD, or shape-checks it. A mod zip full of JSON
    /// must never be mistaken for a preset pack, so `shader_presets.json` and `*.mnpreset` are
    /// looked for first, then any other .json (except `mod.json`) that actually has the shape of
    /// presets — an uploader who zips `mypreset.json` should not be silently ignored.
    /// </remarks>
    static JsonObject? PresetsFromBytes(byte[] raw)
    {
        try
        {
            if (raw.Length > 2 && raw[0] == 'P' && raw[1] == 'K')
            {
                using var ms = new MemoryStream(raw);
                using var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
                // ⚠ preset.json IS THE ONE REAL DOWNLOADS USE. Checked against a live GameBanana
                // preset ("Hidden Realism"): the zip holds preset.json + preview.png, with
                // {name, values, author, modified_by, source} inside. shader_presets.json is the
                // multi-preset file and .mnpreset the single-file export.
                var named = z.Entries.Where(e =>
                    Path.GetFileName(e.FullName).Equals("preset.json", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(e.FullName).Equals("shader_presets.json", StringComparison.OrdinalIgnoreCase)
                    || e.FullName.EndsWith(".mnpreset", StringComparison.OrdinalIgnoreCase)).ToList();
                var rest = z.Entries.Where(e =>
                    !named.Contains(e) && e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(e.FullName).Equals("mod.json", StringComparison.OrdinalIgnoreCase));
                foreach (var e in named.Concat(rest))
                {
                    try
                    {
                        using var st = e.Open();
                        using var sr = new StreamReader(st);
                        if (JsonNode.Parse(sr.ReadToEnd()) is JsonObject o && LooksLikePresets(o)) return o;
                    }
                    catch { }
                }
                return null;
            }
            return JsonNode.Parse(System.Text.Encoding.UTF8.GetString(raw)) is JsonObject j
                   && LooksLikePresets(j) ? j : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Is this a presets payload?
    /// </summary>
    /// <remarks>
    /// Three accepted shapes, as the Python launcher accepts: its own <c>{"presets": {...}}</c>
    /// file, a single <c>.mnpreset</c>'s <c>{"values": {...}}</c>, or a bare
    /// <c>{name: {numbers}}</c> map — which is how presets were stored before they had their own
    /// file, and is what the in-game panel writes.
    /// </remarks>
    static bool LooksLikePresets(JsonObject o)
    {
        if (o["presets"] is JsonObject) return true;
        if (o["values"] is JsonObject) return true;
        if (o.Count == 0) return false;
        foreach (var kv in o)
        {
            if (kv.Value is not JsonObject inner) return false;
            foreach (var v in inner)
                if (v.Value is not JsonValue jv || !jv.TryGetValue<double>(out _)) return false;
        }
        return true;
    }

    /// <summary>
    /// Merge downloaded presets into the shared save file.
    /// </summary>
    /// <remarks>
    /// ⚠ NEVER OVERWRITE ONE OF THE USER'S OWN. A pack that happens to use a name they already
    /// have is renamed rather than replacing their work, and the new name is reported so the page
    /// can say so.
    /// </remarks>
    /// <param name="gbId">
    /// The GameBanana submission these presets arrived in, or 0 when they came from a file.
    /// </param>
    /// <remarks>
    /// ⚠ WITHOUT THE STAMP, BROWSE CAN NEVER KNOW A PACK WAS DOWNLOADED. A pack lands in the
    /// presets store, not in mods/, so there is no file and no gamebanana_links entry to find it
    /// by - and the row went on offering Install after every download.
    /// </remarks>
    static (List<string> Added, List<string[]> Renamed) ImportPresets(JsonObject payload, int gbId = 0)
    {
        var added = new List<string>();
        var renamed = new List<string[]>();

        // name -> values, plus name -> who made it
        var incoming = new JsonObject();
        var credits = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        JsonObject CreditOf(JsonNode? src) => new()
        {
            ["author"] = (src?["author"] as JsonValue)?.ToString() ?? "",
            ["modified_by"] = (src?["modified_by"] as JsonValue)?.ToString() ?? "",
            ["source"] = (src?["source"] as JsonValue)?.ToString() ?? "",
        };

        if (payload["presets"] is JsonObject ps)
        {
            foreach (var kv in ps)
            {
                if (kv.Value is not JsonObject one) continue;
                // each entry may itself be {values, author, ...} or a bare value map
                var vals = one["values"] as JsonObject ?? one;
                incoming[kv.Key] = vals.DeepClone();
                credits[kv.Key] = CreditOf(one["values"] is null ? payload : one);
            }
        }
        else if (payload["values"] is JsonObject vs)
        {
            // ⚠ A SINGLE PRESET CARRIES ITS OWN NAME. Calling it "Imported preset" would throw away
            // what the author called it, and two downloads would then collide on that same name.
            var nm = (payload["name"] as JsonValue)?.ToString();
            if (string.IsNullOrWhiteSpace(nm)) nm = "Imported preset";
            incoming[nm] = vs.DeepClone();
            credits[nm] = CreditOf(payload);
        }
        else
        {
            foreach (var kv in payload)
            {
                if (kv.Value is not JsonObject one) continue;
                incoming[kv.Key] = one.DeepClone();
                credits[kv.Key] = CreditOf(null);
            }
        }

        var save = UserSaveJson() ?? [];
        if (save["entity_presets"] is not JsonObject all) { all = []; save["entity_presets"] = all; }
        // ⚠ CREDIT LIVES IN ITS OWN MAP, NOT INSIDE THE PRESET. entity_presets must stay a flat
        // {name: {constant: number}} map or the in-game panel cannot read it — it float-parses every
        // member, and an "author" string there means the whole preset is skipped. The JS console
        // kept authors as a separate map for the same reason.
        if (save["entity_preset_authors"] is not JsonObject auth) { auth = []; save["entity_preset_authors"] = auth; }

        foreach (var kv in incoming)
        {
            if (kv.Value is not JsonObject vals) continue;
            var name = kv.Key;
            if (all.ContainsKey(name))
            {
                int n = 2;
                while (all.ContainsKey($"{kv.Key} ({n})")) n++;
                name = $"{kv.Key} ({n})";
                renamed.Add([kv.Key, name]);
            }
            all[name] = vals.DeepClone();
            var credit = credits.TryGetValue(kv.Key, out var c) ? c.DeepClone().AsObject() : [];
            if (gbId > 0) credit["gb_id"] = gbId;
            auth[name] = credit;
            added.Add(name);
        }
        if (added.Count > 0) SaveUserSaveJson(save);
        return (added, renamed);
    }

    /// <summary>
    /// Download a GameBanana submission's mod file straight into the mods folder.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PER-MOD ProfilePage IS WHERE THE REAL FILES ARE. Its <c>_aFiles</c> entries carry
    /// direct <c>gamebanana.com/dl/&lt;id&gt;</c> URLs. The mod-level download URL is a chooser page
    /// that returns HTML, not bytes, so downloading that writes a web page into mods/.
    /// <para>
    /// Both <c>.zip</c> and <c>.tpf</c> are accepted: a Texmod texture pack is a mod this launcher
    /// can now use directly, and those are commonly uploaded bare rather than zipped.
    /// </para>
    /// <para>
    /// ⚠ A COLLIDING NAME IS NOT OVERWRITTEN. Two submissions called <c>skin.zip</c> are a real
    /// thing, and silently replacing a mod the user already had would lose it - the id is appended
    /// instead.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Fill in each mod's like count and its author's subscriber count.
    /// </summary>
    /// <remarks>
    /// ⚠ NEITHER IS IN THE SUBFEED - verified against the live API, whose records carry
    /// <c>_nViewCount</c> and nothing else countable. They exist only on the per-mod ProfilePage,
    /// so this is one extra request per mod, run concurrently because they are independent and
    /// purely I/O-bound.
    /// <para>
    /// ⚠ BEST-EFFORT, NEVER FATAL. A mod whose fetch fails or times out simply keeps nulls, and the
    /// page already omits a stat that is null - losing "♥ 12" is not worth failing the whole Browse
    /// listing over.
    /// </para>
    /// </remarks>
    static async Task EnrichGbStats(List<GbItem> items)
    {
        if (items.Count == 0) return;
        using var gate = new SemaphoreSlim(6);

        async Task One(GbItem it)
        {
            await gate.WaitAsync();
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, $"{GameBananaApi}/Mod/{it.id}/ProfilePage");
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
                using var resp = await Http.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var r = doc.RootElement;
                if (r.TryGetProperty("_nLikeCount", out var lk) && lk.TryGetInt32(out var likes))
                    it.likes = likes;
                if (r.TryGetProperty("_aSubmitter", out var sub) &&
                    sub.ValueKind == JsonValueKind.Object &&
                    sub.TryGetProperty("_nSubscriberCount", out var sc) && sc.TryGetInt32(out var subs))
                    it.submitter_subscribers = subs;
            }
            catch { }
            finally { gate.Release(); }
        }

        await Task.WhenAll(items.Select(One));
    }

    /// <summary>
    /// One row of the Browse list.
    /// </summary>
    /// <remarks>
    /// A named class rather than an anonymous object because <see cref="EnrichGbStats"/> fills two
    /// of its fields in afterwards, which an anonymous type's read-only properties cannot do.
    /// </remarks>
    sealed class GbItem
    {
        public int id { get; set; }
        public string? name { get; set; }
        public string category { get; set; } = "";
        public string? author { get; set; }
        public string? author_url { get; set; }
        public string? profile_url { get; set; }
        public string? thumb { get; set; }
        public int? views { get; set; }
        public string? version { get; set; }
        public bool has_files { get; set; }
        public int? date_added { get; set; }
        public string? installed_filename { get; set; }
        /// <summary>Installed, and GameBanana has a newer file of it (ApiUpdates).</summary>
        public bool update { get; set; }
        public string[] installed_presets { get; set; } = [];
        public int? likes { get; set; }
        public int? submitter_subscribers { get; set; }
    }

    public async Task<object> gamebanana_install(string? id)
    {
        if (!int.TryParse(id, out var modId) || modId <= 0)
            return new { ok = false, error = "bad mod id" };

        JsonDocument doc;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{GameBananaApi}/Mod/{modId}/ProfilePage");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }

        using (doc)
        {
            var root = doc.RootElement;
            string? profile = root.TryGetProperty("_sProfileUrl", out var pu) && pu.ValueKind == JsonValueKind.String
                ? pu.GetString() : null;

            // _aFiles is usually an array, but the API also returns it keyed by file id
            var files = new List<JsonElement>();
            if (root.TryGetProperty("_aFiles", out var af))
            {
                if (af.ValueKind == JsonValueKind.Array) files.AddRange(af.EnumerateArray());
                else if (af.ValueKind == JsonValueKind.Object)
                    foreach (var pr in af.EnumerateObject()) files.Add(pr.Value);
            }

            static string? S(JsonElement e, string k) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) &&
                v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var pick = files.FirstOrDefault(f =>
            {
                var n = (S(f, "_sFile") ?? "").ToLowerInvariant();
                return n.EndsWith(".zip") || n.EndsWith(".tpf");
            });

            if (pick.ValueKind != JsonValueKind.Object || S(pick, "_sDownloadUrl") is null)
                return new
                {
                    ok = false,
                    error = "no .zip or .tpf on this mod — open its GameBanana page to download manually",
                    profile_url = profile,
                };

            var gbName = root.TryGetProperty("_sName", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() ?? "" : "";
            var gbAuthor = root.TryGetProperty("_aSubmitter", out var sb) ? S(sb, "_sName") ?? "" : "";
            var gbAuthorUrl = root.TryGetProperty("_aSubmitter", out var sb2) ? S(sb2, "_sProfileUrl") ?? "" : "";
            long fileId = pick.TryGetProperty("_idRow", out var fr) && fr.ValueKind == JsonValueKind.Number && fr.TryGetInt64(out var fl) ? fl : 0;
            long fileDate = pick.TryGetProperty("_tsDateAdded", out var fd) && fd.ValueKind == JsonValueKind.Number && fd.TryGetInt64(out var fdl) ? fdl : 0;

            // ⚠ TAKE ONLY THE FILE NAME. This string comes from the internet, and a name carrying
            // a path would otherwise write outside the mods folder.
            var safe = Path.GetFileName(S(pick, "_sFile") ?? $"gb{modId}.zip");
            foreach (var bad in Path.GetInvalidFileNameChars()) safe = safe.Replace(bad, '_');
            if (safe.Length == 0) safe = $"gb{modId}.zip";

            // ⚠ TO A FILE, NOT INTO MEMORY, AND WITH NO 15 s CAP. The shared HttpClient gives up after 15 s, which a 180 MB
            // pack (GameBanana 760871) never makes: "the launcher wont let me download it". The temporary file is a .zip so
            // ModPacks can read it; it lives in cache/, never in mods/, so a half download is never taken for a mod.
            var downloads = Path.Combine(AppDir, "cache", "downloads");
            Directory.CreateDirectory(downloads);
            var tmp = Path.Combine(downloads, $"gb{modId}-{Guid.NewGuid().ToString("N")[..8]}{(safe.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase) ? ".tpf" : ".zip")}");
            try
            {
                long got;
                try { got = await DownloadTo(S(pick, "_sDownloadUrl")!, tmp, gbName.Length > 0 ? gbName : safe); }
                catch (OperationCanceledException) { return new { ok = false, error = "download failed: GameBanana stopped sending it for 30 seconds" }; }
                catch (Exception e) { return new { ok = false, error = "download failed: " + e.Message }; }

                if (got == 0) return new { ok = false, error = "the download was empty" };

                // ⚠ A PRESET PACK IS NOT A MOD. It has nothing to install into the game, so dropping it
                // in mods/ leaves a file that can never be enabled and the presets never appear. The
                // page already handles kind="presets" and sends the user to the Shaders tab.
                // (presets are a few KB: a big download is never read into memory to ask)
                var pack = got < 32 << 20 ? PresetsFromBytes(await File.ReadAllBytesAsync(tmp)) : null;
                if (pack is not null)
                {
                    var (added, renamed) = ImportPresets(pack, modId);
                    return new { ok = true, kind = "presets", added, renamed, name = gbName, author = gbAuthor };
                }

                var link = new GbLink
                {
                    id = modId, profile_url = profile ?? "", name = gbName, author = gbAuthor, submitter_url = gbAuthorUrl,
                    file_id = fileId, file_date = fileDate,
                };
                var shot = (await FetchGbThumb(root)).Shot;

                // ── a PACK of mods (or a zip round one mod): unpacked, never put in mods/ as a zip (ModPacks) ──────────
                if (safe.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && ModPacks.Waits(tmp))
                {
                    var about = new JsonObject
                    {
                        ["author"] = gbAuthor,
                        ["unpacked_from"] = safe,
                        ["gamebanana"] = new JsonObject
                        {
                            ["id"] = modId, ["file_id"] = fileId, ["file"] = safe, ["file_date"] = fileDate,
                            ["profile_url"] = profile ?? "", ["submitter_url"] = gbAuthorUrl,
                        },
                    };
                    if (gbName.Length > 0) about["name"] = gbName;
                    var made = await Task.Run(() => ModPacks.Unpack(tmp, ModsDir, gbName.Length > 0 ? gbName : Path.GetFileNameWithoutExtension(safe), about, s => Host?.Status(s)));
                    if (shot is { } ps)
                        try
                        {
                            if (made.Pack) File.WriteAllBytes(Path.Combine(ModsDir, made.Id.TrimEnd('/'), GbThumbPrefix + ps.Ext), ps.Raw);
                            else PutThumb(Path.Combine(ModsDir, made.Id), ps);
                        }
                        catch { }   // a missing picture is not a failed install
                    var mlinks = LoadGbLinks();
                    mlinks[made.Id] = link;
                    SaveGbLinks(mlinks);
                    _gbLinks = mlinks;
                    int adopted = made.Pack ? AdoptLoose(made.Id) : 0;
                    return new { ok = true, kind = made.Pack ? "pack" : "mod", filename = made.Id, mods = made.Mods, name = made.Name, adopted };
                }

                Directory.CreateDirectory(ModsDir);
                var dest = Path.Combine(ModsDir, safe);
                if (File.Exists(dest))
                {
                    var stem = Path.GetFileNameWithoutExtension(safe);
                    var ext = Path.GetExtension(safe);
                    safe = $"{stem}_gb{modId}{ext}";
                    dest = Path.Combine(ModsDir, safe);
                }
                File.Move(tmp, dest, overwrite: true);

                // ── keep the submission's own thumbnail with the mod ────────────────────────
                //
                // The Mods tab shows it beside the mod's name. Storing it inside the zip now means
                // the list never waits on the network to draw itself.
                if (dest.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && shot is { } one) PutThumb(dest, one);

                // remember where it came from, so Browse can show it as installed and the Mods tab
                // can credit the author
                var links = LoadGbLinks();
                links[safe] = link;
                SaveGbLinks(links);

                return new { ok = true, filename = safe };
            }
            catch (Exception e) { return new { ok = false, error = e.Message }; }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }
    }

    /// <summary>A downloaded mod's picture, put inside its zip (once).</summary>
    static void PutThumb(string zip, (string Ext, byte[] Raw) shot)
    {
        try
        {
            using var zw = ZipFile.Open(zip, ZipArchiveMode.Update);
            if (ThumbEntry(zw) is null)
            {
                var e = zw.CreateEntry(GbThumbPrefix + shot.Ext);
                using var st = e.Open();
                st.Write(shot.Raw, 0, shot.Raw.Length);
            }
        }
        catch { }   // a missing picture is not a failed install
    }

    /// <summary>For downloads: no time limit on the whole (a pack is hundreds of MB), only on a stall (<see cref="DownloadTo"/>).</summary>
    static readonly HttpClient Downloads = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Download to a file, saying how far it is. Gives up only when nothing arrives for 30 seconds.
    /// </summary>
    async Task<long> DownloadTo(string url, string to, string what)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var resp = await Downloads.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(stall.Token);
        await using var dst = File.Create(to);
        var buf = new byte[1 << 16];
        long done = 0;
        var said = Stopwatch.StartNew();
        for (int n; (n = await src.ReadAsync(buf, stall.Token)) > 0;)
        {
            stall.CancelAfter(TimeSpan.FromSeconds(30));
            await dst.WriteAsync(buf.AsMemory(0, n));
            done += n;
            if (said.ElapsedMilliseconds < 400) continue;
            said.Restart();
            Host?.Status(total > 0
                ? $"Downloading {what}: {done / 1048576.0:n0} of {total / 1048576.0:n0} MB ({100 * done / total}%)"
                : $"Downloading {what}: {done / 1048576.0:n0} MB");
        }
        return done;
    }

    /// <summary>
    /// Rebuild the game menu from the pristine copy and say what it did. Diagnostic, via --dump.
    /// </summary>
    /// <remarks>
    /// The menu is normally rebuilt as part of a launch, which also compiles mods and starts the
    /// game - far too much to run to answer "is the Servers button in the menu". This does the
    /// menu and nothing else.
    /// </remarks>
    public object menu_check()
    {
        try
        {
            // ⚠ WITH THE MODS THAT ARE ACTUALLY ON. Passing an empty list rebuilds the menu as if
            // nothing were enabled, which REMOVES the Custom levels button from the game — a
            // diagnostic must not change what it is looking at.
            var on = (LoadConfig()["enabled_mods"] as JsonArray)?
                     .Select(m => ModPath(m?.ToString()) ?? "")
                     .Where(File.Exists) ?? [];
            var shc = LoadConfig()["shader"] as JsonObject;
            bool On(string key) => shc?[key] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
            var note = CustomLevelsMenu.Apply(ModdedGame, On("enable_custom_levels_menu"), on,
                                              On("enable_servers_menu"));
            var zip = Path.Combine(ModdedGame, "Scenes", "frontend.zip");
            string xml = "";
            using (var z = ZipFile.OpenRead(zip))
            {
                var e = z.GetEntry("menu/frontend.xml");
                if (e is not null) { using var r = new StreamReader(e.Open()); xml = r.ReadToEnd(); }
            }
            var lines = xml.Replace("\r\n", "\n").Split('\n')
                .Where(l => l.Contains("CustomLevelsMenu") || l.Contains("MP_Servers"))
                .Select(l => l.Trim()).ToArray();
            return new { ok = true, note, entries = lines };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    public object launch_texture_browser() => NotYet("the texture browser");

    object NotYet(string what)
    {
        var msg = $"{what} is not in the C# launcher yet — the Python launcher still has it";
        Host?.Status(msg);
        return new { ok = false, error = msg };
    }
}
