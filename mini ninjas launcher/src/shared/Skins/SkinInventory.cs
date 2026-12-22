using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO.Compression;
using System.Numerics;
using MiniNinjas.Data;
using MiniNinjas.Mods;
using MiniNinjas.Overlay.Tpf;

namespace MiniNinjas.Launcher.Skins;

/// <summary>One skin: what one mod does to one thing of one ninja's. A mod that repaints four things is four skins.</summary>
/// <param name="Id">"evil_hero_mod.zip|hiro.weapon"; the game's own look is "default|hiro.weapon".</param>
/// <param name="Part">What it goes on (<see cref="NinjaPart.Key"/>).</param>
/// <param name="How">"game", "paint" (a picture), "model" (another shape, maybe with its picture), "texmod" (a texture pack), "character" (somebody else in the game: no mod, see <see cref="CharacterSkins"/>), "held" (somebody else's weapon: no mod either, <see cref="WeaponSkins"/>), "coloured" (the ninja's own in other colours, <see cref="ColourSkins"/>), "body" (a mod's body for the ninja: its own model from Mod Studio, or a look of the game's it names).</param>
/// <param name="Print">A fingerprint of the look itself, so the same skin kept twice (a pack and a zip of it) shows once.</param>
public sealed record SkinRow(string Id, string Part, string Name, string Author, string File, string How, DateTime Added, string Print = "")
{
    /// <summary>Is it somebody else's in the game: not the ninja's own, and not out of a mod?</summary>
    public bool Borrowed => How is "character" or "held" or "coloured";
    /// <summary>Is it from the phone game (<see cref="MobileOutfits"/>)?</summary>
    public bool Mobile => Id.StartsWith("game|mobile_", StringComparison.Ordinal);
    /// <summary>Is it one somebody made here (<see cref="PresetRow"/>)?</summary>
    public bool Preset => Id.StartsWith("preset|", StringComparison.Ordinal);
    /// <summary>Is it the one to try colours on (<see cref="Presets.Custom"/>)?</summary>
    public bool Custom => Id.StartsWith("preset|" + Presets.Custom, StringComparison.Ordinal);
}

/// <summary>Which skin is worn. One row per part; no row is the game's own look.</summary>
public sealed record WornRow(string Part, string Skin);

/// <summary>A mod file already looked through, so it is only opened again when it changes.</summary>
public sealed record FileRow(string File, string Stamp);

/// <summary>A remembered value.</summary>
public sealed record NoteRow(string Key, string Value);

/// <summary>
/// What the Inventory asks of the logged-in account in multiplayer (accounts.db; see <c>Accounts.Owns</c>).
/// </summary>
/// <param name="Owns">Does it own this item (<see cref="SkinInventory.ItemOf"/>)?</param>
/// <param name="Load">What it wears in multiplayer, part -> skin; null when nobody is logged in.</param>
/// <param name="Keep">It wears this now.</param>
public sealed record OnlineItems(Func<string, bool> Owns, Func<Dictionary<string, string>?> Load, Action<Dictionary<string, string>> Keep);

/// <summary>
/// The skins: the database of them, which one each ninja and weapon is wearing, and what that means
/// for the mods that are switched on.
/// </summary>
/// <remarks>
/// <para>
/// A skin IS a mod (or one piece of one): wearing it switches its mod on, and taking off the last piece
/// of a mod that is nothing but skins switches it off. So the Mods tab and the Inventory are two views of
/// the same thing, and a tick in the Mods tab dresses the ninja in all of that mod's pieces
/// (<see cref="Notice"/>).
/// </para>
/// <para>
/// ⚠ A MOD CAN BE WORN IN PART. Evil Hero repaints Hiro, his hat, his sword and his pack; wearing only its
/// sword launches a copy of the mod with only the sword left in (<see cref="ForLaunch"/>), kept in
/// cache/skins. The mod file itself is never changed.
/// </para>
/// </remarks>
public sealed class SkinInventory
{
    readonly string _appDir, _modsDir;
    readonly Func<List<string>> _enabled;
    readonly Action<List<string>> _setEnabled;
    readonly Func<string, (string Name, string Author)?> _credit;
    readonly Database _db;
    readonly Table<SkinRow> _skins;
    readonly Table<WornRow> _worn;
    readonly Table<FileRow> _files;
    readonly Table<NoteRow> _notes;
    readonly Table<PresetRow> _presets;
    readonly object _gate = new();

    public NinjaModels? Models { get; private set; }

    /// <summary>The game the ninjas (and the characters they can look like) are read out of.</summary>
    public string Game { get; set; } = "";

    /// <param name="enabled">The mods that are switched on, in order (config.json).</param>
    /// <param name="credit">A downloaded mod's real name and author, if it is known where it came from.</param>
    public SkinInventory(string appDir, string modsDir, Func<List<string>> enabled, Action<List<string>> setEnabled,
                         Func<string, (string Name, string Author)?> credit)
    {
        _appDir = appDir; _modsDir = modsDir; _enabled = enabled; _setEnabled = setEnabled; _credit = credit;
        _db = Database.Open(Path.Combine(appDir, "skins.db"), shared: true);
        _skins = _db.Table<SkinRow>("skins", r => r.Id);
        _worn = _db.Table<WornRow>("worn", r => r.Part);
        _files = _db.Table<FileRow>("files", r => r.File);
        _notes = _db.Table<NoteRow>("notes", r => r.Key);
        _presets = _db.Table<PresetRow>("presets", r => r.Id);
        Crosshairs = new(_db, appDir);
        FirstPresets();
    }

    /// <summary>The crosshairs: everybody's, each ninja's own, and the ones kept under a name.</summary>
    public Crosshairs Crosshairs { get; }

    static string DefaultId(string part) => "default|" + part;
    static SkinRow Default(string part) => new(DefaultId(part), part, "Default", "", "", "game", default);

    // ── what there is ───────────────────────────────────────────────────────────────────────

    /// <summary>The skins for one thing, the game's own look first.</summary>
    /// <remarks>
    /// ⚠ The "Custom ..." tile (make your own color) is ALWAYS RIGHT AFTER DEFAULT, before the presets made from it, whatever
    /// they are called (the author 2026-12-21: "i want the make custom suit too be sitting on the right of default independent of
    /// name just allways on the right next too default").
    /// </remarks>
    public List<SkinRow> For(string part)
    {
        SkinRow[] custom = Presets.Can(part) ? [ColourSkins.Row(Custom(part))] : [];
        // ⚠ multiplayer: the game's own things only, locked until the account owns them (the author 2026-12-14: "all unlockiables are
        // the default inventory items only ofc not showing external mods"); a preset needs its custom color
        if (Multiplayer) return [Default(part), .. custom, .. Owns(CustomItem(part)) ? Saved(part) : [], .. Items(part).Skip(custom.Length)];
        var worn = Worn(part).Id;
        // the same look twice is one skin: the one that is worn, else the one that says who made it
        var mine = _skins.Where(s => s.Part == part).GroupBy(s => s.Print.Length > 0 ? s.Print : s.Id)
                         .Select(g => g.OrderByDescending(s => s.Id == worn).ThenByDescending(s => s.Author.Length > 0).ThenBy(s => s.File, StringComparer.OrdinalIgnoreCase).First());
        return [Default(part), .. custom, .. Saved(part), .. Borrowed.Where(r => r.Part == part), .. mine.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.File, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The skin one thing is wearing.</summary>
    public SkinRow Worn(string part) =>
        _worn.Get(part) is { } w && Get(w.Skin) is { } s ? s : Default(part);

    public SkinRow? Get(string id) =>
        id.StartsWith("default|", StringComparison.Ordinal) ? Default(id["default|".Length..]) :
        id.StartsWith("game|", StringComparison.Ordinal) ? Borrowed.FirstOrDefault(r => r.Id == id) :
        id.StartsWith("preset|", StringComparison.Ordinal) ? (Preset(id) is { } p ? ColourSkins.Row(p) : null) : _skins.Get(id);

    /// <summary>What other people in the game look like and carry, and the phone game's when its file is here.</summary>
    SkinRow[] Borrowed => MobileOutfits.Here(_appDir) ? Everything : OfThisGame;
    static readonly SkinRow[] Everything = [.. CharacterSkins.All.Select(c => c.Row), .. WeaponSkins.All.Select(w => w.Row), .. ColourSkins.All];
    static readonly SkinRow[] OfThisGame = [.. Everything.Where(r => !r.Mobile)];

    // ── multiplayer items ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// The account that plays multiplayer: what it owns, and what it wears there (kept with the account, not here).
    /// Null, or <see cref="OnlineItems.Load"/> giving null: nobody is logged in, and nothing is unlocked.
    /// </summary>
    public OnlineItems? Online { get; set; }

    /// <summary>
    /// The unlockables of one thing: its custom color, then the game's own things it can borrow. ⚠ Nothing from outside this
    /// game (the author 2026-12-14: "all unlockiables are the default inventory items only"): not the phone game's outfits either, and
    /// so no holsters.
    /// </summary>
    public List<SkinRow> Items(string part) =>
        [.. Presets.Can(part) ? [ColourSkins.Row(Custom(part))] : Array.Empty<SkinRow>(), .. OfThisGame.Where(r => r.Part == part && part != "hiro.holster")];

    /// <summary>Every unlockable there is, ninja by ninja.</summary>
    public List<SkinRow> Items() => [.. NinjaParts.Parts.SelectMany(p => Items(p.Key))];

    /// <summary>What owning a skin means: its own id, or for a preset its part's custom color.</summary>
    public static string ItemOf(SkinRow s) => s.Preset ? CustomItem(s.Part) : s.Id;

    static string CustomItem(string part) => $"preset|{Presets.Custom}{part}|{part}";

    bool Owns(string item) => Online?.Owns(item) ?? false;

    /// <summary>Can it be worn on the side that is on? Everything in singleplayer; in multiplayer the game's look and what the account owns.</summary>
    public bool Allowed(SkinRow s) => !Multiplayer || s.How == "game" || s.Borrowed && Owns(ItemOf(s));

    /// <summary>Locked: multiplayer, and not owned.</summary>
    public bool Locked(SkinRow s) => !Allowed(s);

    /// <summary>The skin one thing wears in a multiplayer loadout (another player's, to look at).</summary>
    public SkinRow WornIn(Dictionary<string, string> loadout, string part) =>
        loadout.TryGetValue(part, out var id) && Get(id) is { } s && s.Part == part ? s : Default(part);

    /// <summary>
    /// Multiplayer: wear what the logged-in account last wore there, of what it still owns (after a login, a logout, an item
    /// taken away). True when anything changed.
    /// </summary>
    public bool Refit()
    {
        if (!Multiplayer) return false;     // (singleplayer: not even the lock, which a Scan may be holding)
        lock (_gate)
        {
            if (!Multiplayer) return false;
            var want = (Online?.Load() ?? []).Where(w => Get(w.Value) is { } s && s.Part == w.Key && s.How != "game" && Allowed(s)).ToDictionary(w => w.Key, w => w.Value);
            var now = _worn.All().ToDictionary(w => w.Part, w => w.Skin);
            if (now.Count == want.Count && !now.Except(want).Any()) return false;
            _db.Together(() =>
            {
                foreach (var w in now.Keys) if (!want.ContainsKey(w)) _worn.Remove(w);
                foreach (var (part, skin) in want) _worn.Put(new(part, skin));
            });
            return true;
        }
    }

    /// <summary>Multiplayer: what is worn now is the account's (the one place it is kept).</summary>
    void KeepLoadout()
    {
        if (Multiplayer) Online?.Keep(_worn.All().ToDictionary(w => w.Part, w => w.Skin));
    }

    /// <summary>Read the ninjas out of the game (the slow part; off the window's thread).</summary>
    public void LoadModels(string gamePath, Action<string>? say = null)
    {
        if (Models is not null) return;
        // ⚠ not under the lock: it takes seconds, and the window waits on that lock when a mod is ticked
        var models = NinjaModels.Load(gamePath, Path.Combine(_appDir, "cache", "ninjas"), say);
        // the Tengus and whoever else (a game without them still has the ninjas)
        foreach (var l in CharacterSkins.All.Where(l => l.Paint is null && (!l.Mobile || MobileOutfits.Here(_appDir)))) try { CharacterSkins.Get(_appDir, gamePath, l.Who, l.Key); } catch { }
        foreach (var l in WeaponSkins.All.Where(l => !l.Mobile)) try { WeaponSkins.Get(_appDir, gamePath, l.Weapon, l.Key); } catch { }
        lock (_gate)
        {
            Models = models; Game = gamePath;
            // the texture packs could not be told apart before: look at them again
            foreach (var f in _files.All().Where(f => f.Stamp.EndsWith("?", StringComparison.Ordinal))) _files.Remove(f.File);
        }
        Scan();
    }

    /// <summary>Bring the database up to date with the mods folder.</summary>
    public void Scan()
    {
        lock (_gate)
        {
            // (the mods in the packs too, by their ids: "Pack/…/x.zip", ModPacks)
            var here = ModPacks.AllMods(_modsDir).ToList();
            var names = here.Select(f => ModPacks.IdOf(_modsDir, f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var gone in _files.Where(f => !names.Contains(f.File))) Drop(gone.File);

            foreach (var path in here)
            {
                var fn = ModPacks.IdOf(_modsDir, path);
                var fi = new FileInfo(path);
                bool pack = Api.IsTpf(path);
                // "?": a texture pack seen before the game was read, so what it repaints is not known yet
                // (2: the holster is a thing of its own, so every mod is looked through once more. 3: a mod's own body is a skin)
                var stamp = $"3:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" + (pack && Models is null ? "?" : "");
                if (_files.Get(fn)?.Stamp is { } had && (had == stamp || had == stamp.TrimEnd('?'))) continue;
                List<SkinRow> rows;
                try { rows = pack ? FromPack(path, fn) : FromMod(path, fn); }
                catch { rows = []; }          // not a mod we can read: no skins in it
                _db.Together(() =>
                {
                    var ids = rows.Select(r => r.Id).ToHashSet();
                    foreach (var old in _skins.Where(s => Same(s.File, fn) && !ids.Contains(s.Id))) _skins.Remove(old.Id);
                    foreach (var r in rows) _skins.Put(_skins.Get(r.Id) is { } was ? r with { Added = was.Added } : r);
                    _files.Put(new(fn, stamp));
                });
            }
            Holsters();
            foreach (var w in _worn.Where(w => Get(w.Skin) is null)) _worn.Remove(w.Part);
        }
        Notice();
    }

    /// <summary>
    /// Once: whoever wears a mod's sword keeps that mod's holster on. They were one skin until 2026-12-16; now the holster is a
    /// pick of its own, and it would have gone back to the game's.
    /// </summary>
    void Holsters()
    {
        const string sword = "hiro.weapon", holster = "hiro.holster", done = "holsters";
        if (_notes.Get(done) is not null) return;
        string? With(string? skin) => skin is not null && _skins.Get(skin) is { } s && _skins.Get($"{s.File}|{holster}") is { } h ? h.Id : null;
        _db.Together(() =>
        {
            if (_worn.Get(holster) is null && With(_worn.Get(sword)?.Skin) is { } now) _worn.Put(new(holster, now));
            // the singleplayer set, put away while the multiplayer one is on
            if (_notes.Get(Side(false)) is { } away && away.Value.Split('\n').Select(l => l.Split('\t')).FirstOrDefault(l => l[0] == sword) is [_, var skin] && !away.Value.Contains(holster + "\t") && With(skin) is { } then)
                _notes.Put(away with { Value = away.Value + "\n" + holster + "\t" + then });
            _notes.Put(new(done, "1"));
        });
    }

    void Drop(string file) => _db.Together(() =>
    {
        var mine = _skins.Where(s => Same(s.File, file)).ToList();
        foreach (var s in mine) _skins.Remove(s.Id);
        foreach (var s in mine) if (_worn.Get(s.Part)?.Skin == s.Id) TakeOff(s.Part, _enabled());
        _files.Remove(file);
    });

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The skins in a Mod Studio mod: one for every ninja or weapon it repaints or reshapes.</summary>
    List<SkinRow> FromMod(string path, string fn)
    {
        using var m = ModPackage.Open(path);
        if (m.Kind != ModKind.Declarative || m.Manifest?.changes is not { } ch) return [];
        var how = new Dictionary<string, string>();
        foreach (var t in ch.textures ?? []) if (NinjaParts.BySlot(t.slot) is { } p) how[p.Key] = "paint";
        foreach (var k in (ch.meshes ?? []).Keys) if (NinjaParts.ByMesh(k) is { } p) how[p.Key] = "model";
        // a body of the mod's own (Mod Studio, the author 2026-12-22: "not seeing the custom model in my inventory")
        foreach (var who in (ch.characters ?? []).Keys) if (NinjaParts.Part(who + ".body") is { } p) how[p.Key] = "body";
        // a ninja with a side of their picture each (Unmirror), with the game's own colours or the mod's
        foreach (var who in ch.unmirror ?? []) if (Unmirror.Slots.TryGetValue(who, out var sl) && NinjaParts.BySlot(sl) is { } p) how.TryAdd(p.Key, "paint");
        var name = string.IsNullOrWhiteSpace(m.Manifest.name) ? Path.GetFileNameWithoutExtension(fn) : m.Manifest.name.Trim();
        string Print(NinjaPart p)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var t in (ch.textures ?? []).Where(t => p.Slots.Contains(t.slot)).OrderBy(t => t.slot, StringComparer.Ordinal)) { sha.AppendData(Encoding.UTF8.GetBytes(t.slot)); sha.AppendData(m.Read(t.file)); }
            if (p.Mesh is { } mk && ch.meshes?.TryGetValue(mk, out var me) == true && me.ValueKind == JsonValueKind.Object)
                foreach (var k in new[] { "obj", "layer_tex" })
                    if (me.TryGetProperty(k, out var f) && f.GetString() is { Length: > 0 } arc) sha.AppendData(m.Read(arc));
            foreach (var (who, look) in ch.characters ?? [])
                if (p.Key == who + ".body") sha.AppendData(look.StartsWith("file:", StringComparison.Ordinal) ? m.Read(look[5..]) : Encoding.UTF8.GetBytes(look));
            foreach (var who in ch.unmirror ?? [])
                if (Unmirror.Slots.TryGetValue(who, out var sl) && p.Slots.Contains(sl)) sha.AppendData(Encoding.UTF8.GetBytes("two-sided " + sl));
            return Convert.ToHexString(sha.GetHashAndReset(), 0, 8);
        }
        return [.. how.Select(h => new SkinRow($"{fn}|{h.Key}", h.Key, name, m.Manifest.author ?? "", fn, h.Value, DateTime.UtcNow, Print(NinjaParts.Part(h.Key)!)))];
    }

    /// <summary>The skins in a texture pack: it names the pictures it replaces by their hash, which says whose they are.</summary>
    List<SkinRow> FromPack(string path, string fn)
    {
        if (Models is null) return [];
        var mine = TpfFile.Read(path).Values.Select(e => (Entry: e, Part: Models.SlotOfHash.GetValueOrDefault(e.Hash) is { } slot ? NinjaParts.BySlot(slot)?.Key : null))
                          .Where(x => x.Part is not null).OrderBy(x => x.Entry.Hash).GroupBy(x => x.Part!).ToList();
        var (name, author) = _credit(fn) ?? (Path.GetFileNameWithoutExtension(fn), "");
        if (name.Length == 0) name = Path.GetFileNameWithoutExtension(fn);
        return [.. mine.Select(g => new SkinRow($"{fn}|{g.Key}", g.Key, name, author, fn, "texmod", DateTime.UtcNow,
            Convert.ToHexString(SHA256.HashData([.. g.SelectMany(x => x.Entry.Data)]), 0, 8)))];
    }

    // ── wearing ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Put a skin on. Switches its mod on, and off again whichever mod it took the last piece of.</summary>
    public void Wear(string id)
    {
        lock (_gate)
        {
            if (Get(id) is not { } skin) return;
            if (!Allowed(skin)) throw new InvalidOperationException(Online?.Load() is null ? "log in to wear it in multiplayer." : "it's locked in multiplayer.");
            Notice();
            var on = _enabled();
            _db.Together(() =>
            {
                // a texture pack goes on and comes off whole: the game is handed the file itself
                var parts = skin.How == "texmod" ? [.. _skins.Where(s => Same(s.File, skin.File))] : new List<SkinRow> { skin };
                foreach (var s in parts)
                {
                    var was = Worn(s.Part);
                    if (was.How == "texmod" && !Same(was.File, skin.File))
                        foreach (var other in _worn.All().Where(w => _skins.Get(w.Skin) is { } o && Same(o.File, was.File))) _worn.Remove(other.Part);
                    if (s.How == "game") _worn.Remove(s.Part); else _worn.Put(new(s.Part, s.Id));
                    _notes.Remove("under|" + s.Part);
                }
            });
            foreach (var fn in on.ToList())
                if (OnlySkins(fn) && !_worn.All().Any(w => _skins.Get(w.Skin) is { } s && Same(s.File, fn))) on.RemoveAll(x => Same(x, fn));
            if (skin.File.Length > 0 && !on.Any(x => Same(x, skin.File))) on.Add(skin.File);
            _setEnabled(on);
            Remember(on);
            KeepLoadout();
        }
    }

    /// <summary>
    /// Notice ticks made in the Mods tab (or a mod installed, or the order changed) and dress the ninjas to
    /// match: a mod switched on puts on all its pieces, one switched off takes them off.
    /// </summary>
    public void Notice()
    {
        lock (_gate)
        {
            var on = _enabled();
            var before = (_notes.Get("on")?.Value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (on.SequenceEqual(before, StringComparer.OrdinalIgnoreCase)) return;
            // not looked through yet (its skins are not known): come back to it once Scan has been
            bool Known(string fn) => _files.Get(fn) is { } f && !f.Stamp.EndsWith('?');
            // ⚠ multiplayer wears no mod skins: a tick there is for what else the mod has
            if (!Multiplayer) _db.Together(() =>
            {
                foreach (var fn in before.Where(b => !on.Any(o => Same(o, b))))
                    foreach (var s in _skins.Where(s => Same(s.File, fn)))
                        if (_worn.Get(s.Part)?.Skin == s.Id) TakeOff(s.Part, on);
                foreach (var fn in on.Where(o => !before.Any(b => Same(o, b))))
                    foreach (var s in _skins.Where(s => Same(s.File, fn)))
                    {
                        // what it goes on over, so a tick and an untick leave the ninja as they were
                        var was = Worn(s.Part).Id;
                        if (was != s.Id) _notes.Put(new("under|" + s.Part, string.Join('\n', [.. Under(s.Part).Where(u => u != was), was])));
                        _worn.Put(new(s.Part, s.Id));
                    }
            });
            Remember([.. on.Where(fn => Known(fn) || before.Any(b => Same(b, fn)) || !File.Exists(Path.Combine(_modsDir, fn)))]);
        }
    }

    /// <summary>The skins one thing had on before the Mods tab put others over them, the latest last.</summary>
    List<string> Under(string part) => [.. (_notes.Get("under|" + part)?.Value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>
    /// Its skin is gone (its mod switched off or deleted): back to the one it went on over, if that one's mod is
    /// still on. With nothing under it, whatever other mod is on and has one.
    /// </summary>
    void TakeOff(string part, List<string> on)
    {
        var under = Under(part);
        for (; under.Count > 0; under.RemoveAt(under.Count - 1))
        {
            if (Get(under[^1]) is not { } was || (was.File.Length > 0 && !on.Any(o => Same(o, was.File)))) continue;
            under.RemoveAt(under.Count - 1);
            if (was.How == "game") _worn.Remove(part); else _worn.Put(new(part, was.Id));
            _notes.Put(new("under|" + part, string.Join('\n', under)));
            return;
        }
        _notes.Remove("under|" + part);
        var next = on.Select(o => _skins.First(x => x.Part == part && Same(x.File, o))).LastOrDefault(x => x is not null);
        if (next is null) _worn.Remove(part); else _worn.Put(new(part, next.Id));
    }

    /// <summary>
    /// A mod was moved up or down the Mods tab: of the mods that are on and fight over the same thing, the last one
    /// wins. ⚠ Asked for by the move itself -- the order of the list also changes by a mere tick, and that must not
    /// undo a skin picked in the Inventory.
    /// </summary>
    public void Moved(string file)
    {
        lock (_gate)
        {
            var on = _enabled();
            if (!on.Any(o => Same(o, file))) return;
            if (!Multiplayer)
            foreach (var s in _skins.Where(s => Same(s.File, file)))
            {
                var fight = on.Select(o => _skins.First(x => x.Part == s.Part && Same(x.File, o))).OfType<SkinRow>().ToList();
                if (fight.Count > 1) _worn.Put(new(s.Part, fight[^1].Id));
            }
            Remember(on);
        }
    }

    void Remember(List<string> on) => _notes.Put(new("on", string.Join('\n', on)));

    /// <summary>
    /// Mods that moved (a loose mod that turned out to be one of a pack's, ModPacks): old id -> new id. Their skins, what
    /// is worn of them and everything noted about them follow, so the ninjas look the same after as before.
    /// </summary>
    public void Rekey(IReadOnlyDictionary<string, string> moved)
    {
        if (moved.Count == 0) return;
        // a mod id ("Bow.zip"), or a skin of one ("Bow.zip|shun.weapon")
        string Map(string v)
        {
            if (moved.TryGetValue(v, out var to)) return to;
            var bar = v.IndexOf('|');
            return bar > 0 && moved.TryGetValue(v[..bar], out var fileTo) ? fileTo + v[bar..] : v;
        }
        lock (_gate) _db.Together(() =>
        {
            foreach (var s in _skins.Where(s => moved.ContainsKey(s.File)))
            {
                _skins.Remove(s.Id);
                _skins.Put(s with { Id = Map(s.Id), File = Map(s.File) });
            }
            foreach (var w in _worn.All()) if (Map(w.Skin) is var ws && ws != w.Skin) _worn.Put(w with { Skin = ws });
            foreach (var f in _files.Where(f => moved.ContainsKey(f.File)))
            {
                _files.Remove(f.File);
                _files.Put(f with { File = Map(f.File) });
            }
            // "on" (mod ids), "under|part" (skin ids), "worn|singleplayer" ("part<tab>skin"): every field of every line
            foreach (var n in _notes.All())
            {
                var v = string.Join('\n', n.Value.Split('\n').Select(l => string.Join('\t', l.Split('\t').Select(Map))));
                if (v != n.Value) _notes.Put(n with { Value = v });
            }
        });
        lock (_looks) foreach (var k in _looks.Keys.Where(k => Map(k) != k).ToList()) _looks.Remove(k);
    }

    /// <summary>Is the mod nothing but skins? (A mod with levels in it stays on whatever is worn.)</summary>
    bool OnlySkins(string fn)
    {
        if (!_skins.All().Any(s => Same(s.File, fn))) return false;
        var path = Path.Combine(_modsDir, fn);
        try
        {
            if (Api.IsTpf(path)) return Models is null || TpfFile.Read(path).Keys.All(Models.SlotOfHash.ContainsKey);
            using var m = ModPackage.Open(path);
            return !HasMore(m);
        }
        catch { return false; }
    }

    static bool HasMore(ModPackage m) =>
        m.Manifest?.changes is not { } ch || ch.levels is { Count: > 0 } || ch.sounds is { Count: > 0 } || !string.IsNullOrEmpty(ch.console_script) || m.LevelFiles.Any() ||
        (ch.textures ?? []).Any(t => NinjaParts.BySlot(t.slot) is null) || (ch.meshes ?? []).Keys.Any(k => NinjaParts.ByMesh(k) is null) ||
        (ch.characters ?? []).Keys.Any(k => NinjaParts.Part(k + ".body") is null) ||
        (ch.unmirror ?? []).Any(w => !Unmirror.Slots.TryGetValue(w, out var sl) || NinjaParts.BySlot(sl) is null);

    /// <summary>
    /// The mods to launch with: the ones that are on, each cut down to the pieces that are worn.
    /// </summary>
    /// <param name="skinsOnly">
    /// Vanilla++ (the author 2026-12-21: "for vannila++ i want too keep inventory on"): what the Inventory wears and nothing
    /// else. A mod that is no skin stays out, and one that is more than skins comes in as its worn pieces only (no
    /// levels, sounds, console script or code). Texture packs are <see cref="WornPack"/>'s.
    /// </param>
    public List<string> ForLaunch(IEnumerable<string> modPaths, bool skinsOnly = false)
    {
        lock (_gate)
        {
            Scan();
            Refit();
            var outp = new List<string>();
            foreach (var path in modPaths)
            {
                var fn = ModPacks.IdOf(_modsDir, path);
                if (skinsOnly && Api.IsTpf(path)) continue;
                if (Multiplayer && _skins.Where(s => Same(s.File, fn) && s.How == "texmod").Count > 0 && OnlySkins(fn)) continue;
                var mine = _skins.Where(s => Same(s.File, fn) && s.How != "texmod");
                if (mine.Count == 0 || !File.Exists(path)) { if (!skinsOnly) outp.Add(path); continue; }
                try
                {
                    var keep = mine.Where(s => _worn.Get(s.Part)?.Skin == s.Id).Select(s => s.Part).ToHashSet();
                    bool more;
                    using (var m = ModPackage.Open(path)) more = HasMore(m);
                    if (keep.Count == 0 && (!more || skinsOnly)) continue;
                    outp.Add(Cut(path, keep, only: skinsOnly && more));
                }
                catch { if (!skinsOnly) outp.Add(path); }          // whole, rather than not at all (Vanilla++: not at all)
            }
            foreach (var c in CharacterSkins.All.Where(c => Worn(c.Part).Id == c.Id)) outp.Add(CharacterSkins.ModFile(_appDir, Game, c));
            foreach (var w in WeaponSkins.All.Where(w => Worn(w.Part).Id == w.Id))
                // one in each hand (Tora, Shun) makes their picture: it brings the one they are worn in (painted), when it is not their own
                outp.Add(ClawSwap.For(w.Weapon) is { } hands
                    ? ClawSkins.ModFile(_appDir, w, Worn($"{hands.Part}.body") is { How: not "game" } body ? LookOf(body).Tex.GetValueOrDefault(hands.Who) : null)
                    : WeaponSkins.ModFile(_appDir, w));
            foreach (var k in Presets.Kinds) if (Worn(k.Part) is { How: "coloured" } s) outp.Add(ColourSkins.ModFile(_appDir, Game, s));
            if (!Multiplayer && MobileOutfits.Here(_appDir))
                foreach (var slot in new[] { "Sword", "Holster", "Hammer" })
                    try { if (!outp.Any(p => Paints(p, slot))) outp.Add(MobileOutfits.OwnPicture(_appDir, Game, slot)); }
                    catch { }                       // (then it has its own from the first Launch with one on)
            ColourSkins.Tidy(_appDir, outp);
            return outp;
        }
    }

    /// <summary>
    /// Vanilla++: is this texture pack worn in the Inventory, and nothing but skins? Then the game gets it, like the
    /// Inventory's other skins (it is handed the file itself: a pack cannot be cut).
    /// </summary>
    public bool WornPack(string fn)
    {
        lock (_gate)
            return !Multiplayer && OnlySkins(fn) && _worn.All().Any(w => _skins.Get(w.Skin) is { How: "texmod" } s && Same(s.File, fn));
    }

    static bool Paints(string path, string slot)
    {
        try { using var m = ModPackage.Open(path); return m.Manifest?.changes?.textures?.Any(t => t.slot == slot) == true; }
        catch { return false; }                     // (a texture pack: it paints nothing in the files)
    }

    /// <summary>
    /// The mod with only these pieces in it (in cache/skins), or the mod itself when that is all of them.
    /// <paramref name="only"/>: and nothing that is no skin (Vanilla++), so no levels, sounds, console script or code.
    /// </summary>
    /// <remarks>
    /// ⚠ A model's own picture comes along. An older mod names it only as the mesh's <c>layer_tex</c>, which the
    /// compiler does not look at, so the new sword wore the old sword's picture; a weapon wears what the
    /// Inventory shows it in (the Python launcher painted it the same way).
    /// </remarks>
    string Cut(string path, HashSet<string> keep, bool only = false)
    {
        JsonObject man;
        using (var z = ZipFile.OpenRead(path))
        using (var s = z.GetEntry("mod.json")!.Open()) man = (JsonObject)JsonNode.Parse(s)!;
        var ch = (JsonObject)man["changes"]!;
        bool changed = false;
        var drop = new HashSet<string>();
        var textures = new JsonArray();
        var slots = new HashSet<string>();
        foreach (var t in ch["textures"] as JsonArray ?? [])
        {
            var slot = t?["slot"]?.ToString() ?? ""; var file = t?["file"]?.ToString() ?? "";
            if (NinjaParts.BySlot(slot) is { } p ? !keep.Contains(p.Key) : only) { changed = true; drop.Add(file); continue; }
            textures.Add(t!.DeepClone()); slots.Add(slot);
        }
        var meshes = new JsonObject();
        foreach (var (k, v) in ch["meshes"] as JsonObject ?? [])
        {
            if (NinjaParts.ByMesh(k) is { } p)
            {
                if (!keep.Contains(p.Key)) { changed = true; if (v?["obj"]?.ToString() is { } o) drop.Add(o); if (v?["layer_tex"]?.ToString() is { } l) drop.Add(l); continue; }
                if (v?["layer_tex"]?.ToString() is { Length: > 0 } tex && p.Slots.Length > 0 && !slots.Contains(p.Slots[0]))
                { textures.Add(new JsonObject { ["slot"] = p.Slots[0], ["file"] = tex }); slots.Add(p.Slots[0]); changed = true; }
            }
            else if (only) { changed = true; if (v?["obj"]?.ToString() is { } o) drop.Add(o); if (v?["layer_tex"]?.ToString() is { } l) drop.Add(l); continue; }
            meshes[k] = v?.DeepClone();
        }
        // a body (its own model in the mod, "file:...", or one of the game's looks)
        var characters = new JsonObject();
        foreach (var (who, v) in ch["characters"] as JsonObject ?? [])
        {
            var look = v?.ToString() ?? "";
            if (NinjaParts.Part(who + ".body") is { } p ? !keep.Contains(p.Key) : only)
            {
                changed = true;
                if (look.StartsWith("file:", StringComparison.Ordinal)) drop.Add(look[5..]);
                continue;
            }
            characters[who] = v?.DeepClone();
        }
        // a ninja with a side of their picture each (Unmirror) stays so while their body is worn: their picture is laid out for it
        var sides = new JsonArray();
        foreach (var w in ch["unmirror"] as JsonArray ?? [])
        {
            var who = w?.ToString() ?? "";
            if (Unmirror.Slots.TryGetValue(who, out var sl) && (NinjaParts.BySlot(sl) is { } p ? keep.Contains(p.Key) : !only)) sides.Add(who);
            else changed = true;
        }
        // (Vanilla++: what is no skin goes, files and all)
        bool Gone(string entry) => only && (entry.StartsWith("levels/", StringComparison.OrdinalIgnoreCase) || entry.StartsWith("code/", StringComparison.OrdinalIgnoreCase));
        if (only)
        {
            foreach (var s in ch["sounds"] as JsonArray ?? []) if (s?["file"]?.ToString() is { } f) drop.Add(f);
            foreach (var k in new[] { "sounds", "levels", "console_script" }) changed |= ch.Remove(k);
            changed |= man.Remove("code");
            using var z = ZipFile.OpenRead(path);
            changed |= z.Entries.Any(e => Gone(e.FullName));
        }
        if (!changed) return path;
        ch["textures"] = textures; ch["meshes"] = meshes; ch["characters"] = characters.Count > 0 ? characters : null;
        ch["unmirror"] = sides.Count > 0 ? sides : null;
        foreach (var t in textures) drop.Remove(t?["file"]?.ToString() ?? "");

        var text = man.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var fi = new FileInfo(path);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}:{text}")), 0, 5).ToLowerInvariant();
        // (Vanilla++'s, skins only, start with "s", never a hex digit: one of each is kept, so going between Modded and Vanilla++
        // makes and compiles neither again)
        if (only) id = "s" + id[1..];
        var dir = Path.Combine(_appDir, "cache", "skins");
        var stem = Path.GetFileNameWithoutExtension(path);
        var outp = Path.Combine(dir, $"{stem} ({id}).zip");
        if (File.Exists(outp)) return outp;
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, "*.zip").Where(f => Path.GetFileName(f).StartsWith(stem + " (", StringComparison.OrdinalIgnoreCase)
                                                                             && Path.GetFileName(f).StartsWith(stem + " (s", StringComparison.OrdinalIgnoreCase) == only)) try { File.Delete(old); } catch { }
        var tmp = outp + ".part";
        using (var src = ZipFile.OpenRead(path))
        using (var dst = new ZipArchive(File.Create(tmp), ZipArchiveMode.Create))
            foreach (var e in src.Entries)
            {
                if (drop.Contains(e.FullName) || Gone(e.FullName) || e.FullName.EndsWith('/')) continue;
                using var o = dst.CreateEntry(e.FullName, CompressionLevel.Fastest).Open();
                if (e.FullName == "mod.json") { o.Write(Encoding.UTF8.GetBytes(text)); continue; }
                using var i = e.Open(); i.CopyTo(o);
            }
        File.Move(tmp, outp, overwrite: true);
        return outp;
    }

    /// <summary>
    /// Delete the mods made here (cache/skins) that can never be launched again: pieces of a mod that is gone, and
    /// what an older launcher made.
    /// </summary>
    /// <returns>The mods that are left here.</returns>
    public List<string> Tidy()
    {
        var dir = Path.Combine(_appDir, "cache", "skins");
        if (!Directory.Exists(dir)) return [];
        lock (_gate)
        {
            var all = Directory.GetFiles(dir, "*.zip").ToList();
            // "Evil Hero (903384cfa8)" is made out of "Evil Hero" (see Cut)
            // (a mod in a pack too: by its name wherever it is, ModPacks)
            var mods = ModPacks.AllMods(_modsDir).Select(Path.GetFileNameWithoutExtension).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var gone = all.Where(f => Path.GetFileNameWithoutExtension(f) is [.., ' ', '(', _, _, _, _, _, _, _, _, _, _, ')'] name && !mods.Contains(name[..^13])).ToList();
            // "Samurai Sword 1" was what "Samurai Sword 2" is now (the "Made" of the kind of skin it is)
            gone.AddRange(all.Except(gone)
                .Select(f => (File: f, Name: Path.GetFileNameWithoutExtension(f)))
                .Select(f => (f.File, Space: f.Name.LastIndexOf(' '), f.Name))
                .Where(f => f.Space > 0 && int.TryParse(f.Name[(f.Space + 1)..], out _))
                .GroupBy(f => f.Name[..f.Space], StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => g.OrderByDescending(f => int.Parse(f.Name[(f.Space + 1)..])).Skip(1)).Select(f => f.File));
            foreach (var f in gone) try { File.Delete(f); all.Remove(f); } catch { }
            return [.. all.Select(f => Path.GetFileNameWithoutExtension(f))];
        }
    }

    // ── singleplayer and multiplayer ────────────────────────────────────────────────────────

    /// <summary>Which of the two sets of skins is on: the ones for singleplayer, or the ones for multiplayer.</summary>
    public bool Multiplayer => _notes.Get("side")?.Value == "multiplayer";

    static string Side(bool multiplayer) => "worn|" + (multiplayer ? "multiplayer" : "singleplayer");

    /// <summary>
    /// Change over to the other set: what is worn now is put away for next time, and the mods that go with the
    /// other set are the ones switched on. Mods that are more than skins are left as they are.
    /// </summary>
    /// <remarks>
    /// ⚠ The multiplayer set is the logged-in ACCOUNT's (<see cref="Online"/>), of what it owns: it starts out empty, the
    /// game's own look (the author 2026-12-14). The singleplayer one is kept here.
    /// </remarks>
    public void Use(bool multiplayer)
    {
        lock (_gate)
        {
            if (multiplayer == Multiplayer) return;
            Notice();
            var away = _worn.All().ToList();
            var next = multiplayer ? null : _notes.Get(Side(false))?.Value;
            if (!multiplayer) KeepLoadout();
            _db.Together(() =>
            {
                if (multiplayer) _notes.Put(new(Side(false), string.Join('\n', away.Select(w => w.Part + "\t" + w.Skin))));
                _notes.Put(new("side", multiplayer ? "multiplayer" : "singleplayer"));
                foreach (var w in away) _worn.Remove(w.Part);
                foreach (var line in (next ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    if (line.Split('\t') is [var part, var skin] && Get(skin) is { } s && s.Part == part) _worn.Put(new(part, skin));
                foreach (var n in _notes.Where(n => n.Key.StartsWith("under|", StringComparison.Ordinal))) _notes.Remove(n.Key);
            });
            if (multiplayer) Refit();
            var on = _enabled();
            var needed = _worn.All().Select(w => _skins.Get(w.Skin)?.File).OfType<string>().Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var fn in on.ToList()) if (!needed.Any(n => Same(n, fn)) && OnlySkins(fn)) on.RemoveAll(x => Same(x, fn));
            foreach (var fn in needed) if (!on.Any(x => Same(x, fn))) on.Add(fn);
            _setEnabled(on);
            Remember(on);
        }
    }

    // ── presets ─────────────────────────────────────────────────────────────────────────────

    static string PresetOf(string skinId) => skinId.Split('|') is { Length: > 1 } s ? s[1] : "";

    /// <summary>The one that is not a preset yet (<see cref="Presets.Custom"/>).</summary>
    PresetRow Custom(string part) => _presets.Get(Presets.Custom + part) ?? new(Presets.Custom + part, part, Presets.Of(part)!.Custom, Presets.Start[0], default);

    PresetRow? Preset(string skinId) =>
        PresetOf(skinId) is var id && id.StartsWith(Presets.Custom, StringComparison.Ordinal) && Presets.Can(id[Presets.Custom.Length..]) ? Custom(id[Presets.Custom.Length..]) : _presets.Get(id);

    /// <summary>The presets made for one thing, the oldest first.</summary>
    public List<SkinRow> Saved(string part) => [.. Made(part).OrderBy(p => p.Added).Select(ColourSkins.Row)];

    List<PresetRow> Made(string part) => _presets.Where(p => p.Part == part && p.Id != Presets.Custom + part);

    /// <summary>Make another one, in <paramref name="colour"/> or else in one the others are not.</summary>
    public SkinRow AddPreset(string part, string? colour = null)
    {
        lock (_gate)
        {
            var had = Made(part);
            int n = 1;
            while (had.Any(p => Same(p.Name, $"Preset {n}"))) n++;
            colour ??= Presets.Start.FirstOrDefault(c => !had.Any(p => Same(p.Colour.Split(',')[0], c))) ?? Presets.Start[had.Count % Presets.Start.Length];
            var made = new PresetRow(Guid.NewGuid().ToString("N")[..10], part, $"Preset {n}", colour, DateTime.UtcNow);
            _presets.Put(made);
            return ColourSkins.Row(made);
        }
    }

    /// <summary>Give one another name or another colour (null: the one it has). Null when it is not there any more.</summary>
    public SkinRow? ChangePreset(string skinId, string? name = null, string? colour = null)
    {
        if (!PresetOf(skinId).StartsWith(Presets.Custom, StringComparison.Ordinal)) return Changed(skinId, name, colour);
        if (Preset(skinId) is not { } one) return null;
        if (colour is not null && colour != one.Colour) _presets.Put(one = one with { Colour = colour });
        return ColourSkins.Row(one);
    }

    SkinRow? Changed(string skinId, string? name, string? colour) =>
        _presets.Change(PresetOf(skinId), p => p with { Name = string.IsNullOrWhiteSpace(name) ? p.Name : name.Trim(), Colour = colour ?? p.Colour }) is { } now ? ColourSkins.Row(now) : null;

    /// <summary>Throw one away. Whoever wears it goes back to the game's own look.</summary>
    public void DeletePreset(string skinId)
    {
        lock (_gate)
            _db.Together(() =>
            {
                foreach (var w in _worn.Where(w => w.Skin == skinId)) _worn.Remove(w.Part);
                _presets.Remove(PresetOf(skinId));
                KeepLoadout();
            });
    }

    /// <summary>For its first hours (2026-12-11) there was one flute of any colour, and colours saved for it without names.</summary>
    void FirstPresets()
    {
        const string part = "suzume.weapon", one = "game|custom_flute|" + part;
        var colours = _db.Table<PresetRow>("colours", r => r.Id);
        var was = _notes.Get("colour|" + part);
        if (was is null && colours.All().Count == 0) return;
        _db.Together(() =>
        {
            foreach (var c in colours.All().OrderBy(c => c.Added)) { ChangePreset(AddPreset(part).Id, null, c.Colour); colours.Remove(c.Id); }
            bool used = _worn.Get(part)?.Skin == one || _notes.Where(n => n.Value.Contains(one)).Count > 0;
            if (was is null) return;
            _notes.Remove(was.Key);
            if (!used) return;
            var mine = Saved(part).FirstOrDefault(s => Same(s.Print, was.Value)) ?? ChangePreset(AddPreset(part).Id, null, was.Value)!;
            if (_worn.Get(part)?.Skin == one) _worn.Put(new(part, mine.Id));
            foreach (var n in _notes.Where(n => n.Value.Contains(one))) _notes.Put(n with { Value = n.Value.Replace(one, mine.Id) });
        });
    }

    // ── pictures ────────────────────────────────────────────────────────────────────────────

    sealed class Look { public readonly Dictionary<string, Rgba> Tex = []; public readonly HashSet<string> Sides = []; public string? Obj; public Rgba? ObjTex; public DrawMesh? Body; public CharacterSkin? Skin; }
    readonly Dictionary<string, (string Stamp, Look Look)> _looks = [];

    /// <summary>What a skin looks like: its pictures and its model, out of its mod.</summary>
    Look LookOf(SkinRow s)
    {
        if (s.How == "game") return new Look();
        var path = Path.Combine(_modsDir, s.File);
        var fi = new FileInfo(s.File.Length > 0 ? path : "none");
        var stamp = s.How == "coloured" ? s.Print : fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "";
        lock (_looks) if (_looks.TryGetValue(s.Id, out var c) && c.Stamp == stamp) return c.Look;
        var look = new Look();
        try
        {
            var part = NinjaParts.Part(s.Part)!;
            if (s.How == "character" && CharacterSkins.All.First(c => c.Id == s.Id) is { Paint: { } slotOf } painted) look.Tex[slotOf] = MobileOutfits.Painted(_appDir, Game, painted);
            else if (s.How == "character") look.Body = CharacterSkins.Picture(_appDir, Game, CharacterSkins.All.First(c => c.Id == s.Id));
            else if (s.How == "coloured") look.Tex[Presets.Of(s.Part)!.Slot] = ColourSkins.Picture(_appDir, Game, s);
            else if (s.How == "held") look.Body = WeaponSkins.Picture(_appDir, Game, WeaponSkins.All.First(w => w.Id == s.Id));
            else if (s.How == "body")
            {
                // a body the mod brings itself, or one of the game's looks it names
                using var m = ModPackage.Open(path);
                var who = s.Part[..s.Part.IndexOf('.')];
                if (m.Manifest?.changes?.characters?.GetValueOrDefault(who) is { } named)
                {
                    if (named.StartsWith("file:", StringComparison.Ordinal))
                    {
                        look.Skin = CharacterSkin.Load(m.Read(named[5..]));
                        look.Body = CharacterSkins.PictureOf(_appDir, Game, who, look.Skin, s.Print);
                    }
                    else if (CharacterSkins.All.FirstOrDefault(c => c.Who == who && c.Key == named && c.Paint is null) is { } game)
                    {
                        look.Skin = CharacterSkins.Get(_appDir, Game, who, named);
                        look.Body = CharacterSkins.Picture(_appDir, Game, game);
                    }
                }
            }
            else if (s.How == "texmod")
            {
                foreach (var (h, e) in TpfFile.Read(path))
                    if (Models?.SlotOfHash.GetValueOrDefault(h) is { } slot && part.Slots.Contains(slot)) look.Tex[slot] = Small(Png.Decode(e.Data));
            }
            else
            {
                using var m = ModPackage.Open(path);
                var ch = m.Manifest!.changes!;
                foreach (var t in ch.textures ?? []) if (part.Slots.Contains(t.slot)) look.Tex[t.slot] = Small(Png.Decode(m.Read(t.file)));
                foreach (var who in ch.unmirror ?? []) if (Unmirror.Slots.TryGetValue(who, out var sl) && part.Slots.Contains(sl)) look.Sides.Add(sl);
                if (part.Mesh is { } mk && ch.meshes?.TryGetValue(mk, out var me) == true && me.ValueKind == JsonValueKind.Object)
                {
                    if (me.TryGetProperty("obj", out var o) && o.GetString() is { } arc) look.Obj = Encoding.UTF8.GetString(m.Read(arc));
                    if (me.TryGetProperty("layer_tex", out var l) && l.ValueKind == JsonValueKind.String) look.ObjTex = Small(Png.Decode(m.Read(l.GetString()!)));
                }
            }
        }
        catch { }          // a picture that will not open: drawn as the game's own
        lock (_looks)
        {
            if (_looks.Count > 40) _looks.Clear();
            _looks[s.Id] = (stamp, look);
        }
        return look;
    }

    /// <summary>⚠ A 4096-wide skin is 32 MB opened; the picture it is drawn into is 300 across.</summary>
    static Rgba Small(Rgba img)
    {
        int max = Math.Max(img.Width, img.Height);
        return max <= 1024 ? img : img.Resize(Math.Max(1, img.Width * 1024 / max), Math.Max(1, img.Height * 1024 / max));
    }

    /// <summary>Which of the ninjas' parts Hiro's head ribbon is.</summary>
    const int RibbonPart = 8;

    List<DrawMesh> Dress(NinjaPart part, SkinRow skin)
    {
        var look = LookOf(skin);
        if (look.Body is { } body) return [body];
        if (look.Obj is { } obj)
            return [NinjaModels.FromObj(obj, part.Slots.Select(s => look.Tex.GetValueOrDefault(s)).FirstOrDefault(t => t is not null) ?? look.ObjTex)];
        return [.. part.Model.Select(i => Models!.Get(i, look.Tex.GetValueOrDefault(Models.SlotOf(i)), look.Sides.Contains(Models.SlotOf(i)))).OfType<DrawMesh>()];
    }

    /// <summary>
    /// What to draw for one thing in one skin: a weapon by itself, a ninja dressed in everything they wear.
    /// Null until the ninjas have been read.
    /// </summary>
    /// <param name="wear">Skins to try on instead of what is worn (the preview), by part.</param>
    /// <param name="wornBy">Whose the rest is (another player's loadout); null: what is worn here.</param>
    public Scene? Show(string partKey, SkinRow skin, Func<string, SkinRow>? wornBy = null)
    {
        if (Models is null || NinjaParts.Part(partKey) is not { } part) return null;
        SkinRow Worn(string p) => wornBy?.Invoke(p) ?? this.Worn(p);
        var ninja = NinjaParts.NinjaOf(partKey);
        SkinRow Of(NinjaPart p) => p.Key == partKey ? skin : Worn(p.Key);
        if (part.Kind == "weapon")
        {
            // the claws are part of the body: they wear its skin
            var from = part.Slots.Length == 0 ? ninja.Parts[0] : part;
            var look = LookOf(from == part ? skin : Worn(from.Key));
            var like = part.Model.Select(i => Models.Get(i, null)).OfType<DrawMesh>().ToList();
            if (part.Slots.Length == 0 && skin.How != "held")
                return new Scene(NinjaModels.Closer([.. part.Model.Select(i => Models.Get(i, look.Tex.GetValueOrDefault(Models.SlotOf(i)), look.Sides.Contains(Models.SlotOf(i)))).OfType<DrawMesh>()]), Upright: true, new View(0.25f, 0.12f, 0, 0.86f, false));
            var mine = Dress(part, skin);
            return new Scene(NinjaModels.LayOut(mine, skin.How == "held" ? mine : like), Upright: false, new View(0.3f, 0.2f, 0.7f, 0.94f, false));
        }
        if (partKey == "hiro.holster")
        {
            var mine = Dress(part, skin);
            return new Scene(NinjaModels.LayOut(mine, skin.How == "held" ? mine : [.. part.Model.Select(i => Models.Get(i, null)).OfType<DrawMesh>()]), Upright: false, new View(0.3f, 0.2f, 0.7f, 0.94f, false));
        }
        if (partKey == "hiro.hat") return new Scene(Dress(part, skin), Upright: true, new View(0.4f, 0.25f, 0, 0.92f, false));
        if (partKey == "hiro.pack") return new Scene(Dress(part, skin), Upright: true, new View(0.4f, 0.2f, 0, 0.92f, false));

        var all = Dress(part, skin);
        // a body of a mod's own may leave his backpack off, and his ribbon (see under)
        var own = skin.How == "body" && partKey == "hiro.body" ? LookOf(skin).Skin : null;
        if (ninja.Key == "hiro")
        {
            if (own is null || own.Keep.Contains("Scroll")) all.AddRange(Dress(NinjaParts.Part("hiro.pack")!, Of(NinjaParts.Part("hiro.pack")!)));
            // the sword and the holster on his back
            foreach (var key in new[] { "hiro.weapon", "hiro.holster" })
            {
                var worn = Worn(key);
                foreach (var m in Dress(NinjaParts.Part(key)!, worn)) if (Models.OnBack(m, raw: worn.How == "held") is { } there) all.Add(there);
            }
            // his head ribbon, when the look has one
            var tied = own ?? (skin.How == "character" && CharacterSkins.All.FirstOrDefault(c => c.Id == skin.Id) is { NoTie: false } look ? CharacterSkins.Get(_appDir, Game, look.Who, look.Key) : null);
            if (tied is { NoTie: false, Own: [var x, var y, var w, var h] } && Models.Get(RibbonPart, null) is { } ribbon)
                all.Add(new DrawMesh { Pos = ribbon.Pos, Nrm = ribbon.Nrm, Idx = ribbon.Idx, Tex = tied.Picture, Uv = [.. ribbon.Uv.Select(u => new Vector2(x + u.X * w, y + u.Y * h))] });
        }
        return new Scene(all, Upright: true, new View(0.35f));
    }
}

/// <summary>Something to draw, and how to start looking at it. Upright things turn about the vertical; a weapon turns in the hand.</summary>
public sealed record Scene(List<DrawMesh> Meshes, bool Upright, View View)
{
    public Rgba Draw(int w, int h, float turn = 0, int ss = 2) =>
        SoftRender.Draw(Meshes, w, h, Upright ? View with { Yaw = View.Yaw + turn } : View with { Pitch = View.Pitch + turn }, ss);
}
