using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniNinjas.Mods;

// ─────────────────────────────────────────────────────────────────────────────────────────────
//  The mod file format, as the Mod Studio writes it today ("studio-declarative-1").
//  Read, not invented: this mirrors mod.json from a real exported mod.
// ─────────────────────────────────────────────────────────────────────────────────────────────

public sealed class ModManifest
{
    public string? name { get; set; }
    public string? version { get; set; }
    public string? description { get; set; }
    public string? author { get; set; }
    public string? format { get; set; }
    public ModChanges? changes { get; set; }
    /// <summary>The mod's own program or DLL, if it has one: see docs/code_mods.md.</summary>
    public ModCode? code { get; set; }
}

/// <summary>
/// A mod that runs code of its own (docs/code_mods.md). Everything it names lives under <c>code/</c> in the
/// mod's zip; the launcher unpacks that folder before starting it.
/// </summary>
public sealed class ModCode
{
    /// <summary>Which version of the game's mod connection it was written for (1).</summary>
    public int api { get; set; } = 1;
    /// <summary>A program started once the game is started ("code/my_mod.exe", "code/main.py").</summary>
    public string? run { get; set; }
    /// <summary>What it is started with, after its own name.</summary>
    public List<string>? args { get; set; }
    /// <summary>A 32-bit DLL the game loads into itself when it starts.</summary>
    public string? dll { get; set; }
    /// <summary>What has to be on the PC for <see cref="run"/> to start: "python", or nothing.</summary>
    public string? needs { get; set; }
}

public sealed class ModChanges
{
    /// <summary>target slot -> mesh asset path inside the mod zip.</summary>
    public Dictionary<string, JsonElement>? meshes { get; set; }
    public List<TextureChange>? textures { get; set; }
    public string? console_script { get; set; }
    public List<JsonElement>? levels { get; set; }
    /// <summary>A ninja -> the character they look like ("futo" -> "tengu"): see <see cref="CharacterSkin"/>.</summary>
    public Dictionary<string, string>? characters { get; set; }
    /// <summary>A ninja's weapon -> the one they carry instead ("hammer" -> "tengu_staff"): see <see cref="WeaponSkin"/>.</summary>
    public Dictionary<string, string>? weapons { get; set; }
    /// <summary>The game's sounds this mod has new ones for: see <see cref="SoundChange"/>.</summary>
    public List<SoundChange>? sounds { get; set; }
    /// <summary>Ninjas whose two sides each have their own half of the picture ("hiro", "futo"...): see <see cref="Unmirror"/>.</summary>
#if SHIP_BUILD
    // ⚠ STILL A TEST (the author 2026-12-23: "non mirrored version is only a test"): a release build reads none, so nothing uses it
    [JsonIgnore] public List<string>? unmirror { get => null; set { } }
#else
    public List<string>? unmirror { get; set; }
#endif
}

public sealed record TextureChange(string slot, string file);

/// <summary>
/// A new sound for one of the game's (<see cref="SoundSwap"/>): <paramref name="name"/> is the game's name for it
/// ("SFX/Movement/Whoosh/Whoosh_001.wav"), <paramref name="file"/> the .wav in the mod, <paramref name="from"/> the name of the
/// file it was made from (only to be shown).
/// </summary>
public sealed record SoundChange(string name, string file, string? from = null);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ModManifest))]
[JsonSerializable(typeof(CacheIndex))]
internal partial class ModJson : JsonSerializerContext;

// ─────────────────────────────────────────────────────────────────────────────────────────────

public enum ModKind
{
    /// <summary>Carries intent (textures/meshes) that must be compiled into archive entries.</summary>
    Declarative,
    /// <summary>Carries already-patched level archives; installing is a file copy.</summary>
    Legacy,
}

/// <summary>One mod on disk, opened lazily.</summary>
public sealed class ModPackage : IDisposable
{
    readonly ZipArchive _zip;
    public string Path { get; }
    public string Id { get; }
    public string ContentHash { get; }
    public ModKind Kind { get; }
    public ModManifest? Manifest { get; }

    ModPackage(string path, ZipArchive zip, string hash, ModKind kind, ModManifest? m)
    { Path = path; _zip = zip; ContentHash = hash; Kind = kind; Manifest = m;
      Id = System.IO.Path.GetFileNameWithoutExtension(path); }

    public static ModPackage Open(string path)
    {
        // ⚠ hashed by CONTENT, not mtime. The Python launcher keys its reinstall check on
        // os.path.getmtime, so touching a file forces a full re-bake and an identical rebuild of a
        // mod gets a different key for no reason. Content hashing makes the compile cache hit
        // whenever the bytes are the same, whatever the timestamps say.
        string hash;
        using (var fs = File.OpenRead(path))
            hash = Convert.ToHexString(SHA256.HashData(fs), 0, 12);

        var zip = ZipFile.OpenRead(path);
        ModManifest? man = null;
        var mj = zip.GetEntry("mod.json");
        if (mj is not null)
        {
            using var s = mj.Open();
            using var sr = new StreamReader(s);
            man = JsonSerializer.Deserialize(sr.ReadToEnd(), ModJson.Default.ModManifest);
        }
        var kind = man?.format is not null && man.format.StartsWith("studio-declarative")
                 ? ModKind.Declarative : ModKind.Legacy;
        return new ModPackage(path, zip, hash, kind, man);
    }

    public byte[] Read(string entry)
    {
        var e = _zip.GetEntry(entry) ?? throw new FileNotFoundException($"{entry} not in {Id}");
        using var s = e.Open();
        using var ms = new MemoryStream((int)e.Length);
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public IEnumerable<string> Entries => _zip.Entries.Select(e => e.FullName);

    /// <summary>Custom levels this mod ships, as <c>levels/&lt;CODE&gt;/&lt;file&gt;</c>.</summary>
    public IEnumerable<string> LevelFiles =>
        Entries.Where(n => n.StartsWith("levels/", StringComparison.OrdinalIgnoreCase));

    public void Dispose() => _zip.Dispose();
}

// ─────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Every level archive the game currently has, including custom levels.
/// <para>
/// ⚠ THIS IS WHY MODS REACH CUSTOM LEVELS. A mod's change is "this asset, wherever it appears",
/// and the set of places it appears is whatever is installed right now. Resolving against a list
/// captured when the mod was built means a custom level added later silently has no mods in it.
/// The inventory is fingerprinted, so installing or removing a level changes the fingerprint and
/// the affected mods re-resolve on the next apply.
/// </para>
/// </summary>
public sealed class ArchiveInventory
{
    public string Root { get; }
    public List<string> Archives { get; }      // game-root-relative, forward slashes
    public string Fingerprint { get; }

    ArchiveInventory(string root, List<string> archives, string fp)
    { Root = root; Archives = archives; Fingerprint = fp; }

    public static ArchiveInventory Scan(string gameRoot)
    {
        var scenes = Path.Combine(gameRoot, "Scenes");
        var list = new List<string>();
        if (Directory.Exists(scenes))
            foreach (var f in Directory.EnumerateFiles(scenes, "*.zip", SearchOption.AllDirectories))
                list.Add(Path.GetRelativePath(gameRoot, f).Replace(Path.DirectorySeparatorChar, '/'));
        list.Sort(StringComparer.OrdinalIgnoreCase);

        // size is in the fingerprint as well as the name: a custom level rebuilt in place keeps
        // its path, and a mod resolved against the old contents would be stale
        var sb = new StringBuilder();
        foreach (var rel in list)
        {
            var fi = new FileInfo(Path.Combine(gameRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            sb.Append(rel).Append(':').Append(fi.Exists ? fi.Length : -1).Append('|');
        }
        var fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())), 0, 10);
        return new ArchiveInventory(gameRoot, list, fp);
    }

    /// <summary>Is this one of the shipped C## chapters, or a custom level?</summary>
    public static bool IsCustom(string archiveRel)
    {
        var parts = archiveRel.Split('/');
        var code = parts.Length >= 3 ? parts[^2] : "";
        return !(code.Length == 3 && code[0] == 'C' && char.IsDigit(code[1]) && char.IsDigit(code[2]));
    }

    public IEnumerable<string> CustomLevels =>
        Archives.Where(a => a.Contains("/Locations/", StringComparison.OrdinalIgnoreCase) && IsCustom(a));
}

// ─────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Turns a mod into archive-entry replacements. The expensive half of the pipeline.</summary>
public interface IModCompiler
{
    /// <summary>Bumped whenever output could change, so stale cache entries are ignored.</summary>
    int Version { get; }
    ModOverrides Compile(ModPackage mod, ArchiveInventory inv, Action<string>? log = null);
}

/// <summary>Builds a level a mod ships as its Mod Studio source (see <see cref="ModCompiler.LevelBaker"/>).</summary>
public interface ILevelBaker
{
    /// <summary>Changes whenever a level it builds would come out different (template, builder).</summary>
    int Version { get; }

    /// <summary>
    /// The level archive's bytes, built from the mod's entries under <paramref name="source"/> and
    /// the game at <paramref name="gameRoot"/>, under folder <paramref name="code"/> as <paramref name="stem"/>.
    /// </summary>
    byte[] Bake(ModPackage mod, string source, string code, string stem, string gameRoot, Action<string>? log);
}

/// <summary>Raised for a change this port cannot build yet, naming what is missing.</summary>
public sealed class NotPortedException(string what)
    : NotSupportedException($"{what} is still only in the Python baker (scripts/python/import_studio_mod.py)");

/// <summary>
/// What is portable today: mods that ship finished archives, custom levels, console scripts.
/// Texture and mesh compilation still lives in the Python baker and is reported, not guessed —
/// a launcher that silently skipped a change would look like a mod that does nothing.
/// </summary>
public sealed class ModCompiler : IModCompiler
{
    // 5: levels shipped as studio source are baked; level sound banks. The baker's own version rides
    // along, so a new level template or builder redoes the cached builds of source-only levels.
    public int Version => 5_000_000 + (LevelBaker?.Version ?? 0);

    /// <summary>
    /// Builds a level a mod ships as its Mod Studio SOURCE (no prebaked copy) from the player's own
    /// game. Set by the launcher (the builder is the studio's, compiled into it); none means such a
    /// level cannot be played here and says so.
    /// </summary>
    public static ILevelBaker? LevelBaker { get; set; }

    /// <summary>
    /// Another character's model and picture, ready to be put on a ninja: who wears it, what they look like, the
    /// game it comes out of. Set by the launcher.
    /// </summary>
    public static Func<string, string, string, CharacterSkin>? CharacterSkins { get; set; }

    /// <summary>The same for a weapon somebody else in the game carries: (the ninja's weapon, the other one, the game's folder).</summary>
    public static Func<string, string, string, WeaponSkin>? WeaponSkins { get; set; }

    /// <summary>And for one in each hand of a ninja (<see cref="ClawSwap"/>: Tora instead of his claws, Shun instead of his bow): (what goes, the weapon, the game's folder).</summary>
    public static Func<string, string, string, ClawSkin>? ClawSkins { get; set; }

    /// <summary>
    /// The levels a mod declares (<c>changes.levels</c>): a level shipped as source and not prebaked
    /// is BAKED here, and every level gets its sound bank from the player's game (<c>audio_from</c>:
    /// the game loads &lt;stem&gt;.WAV/.WHD from beside the level, and a mod does not carry 38 MB of
    /// the game's own audio).
    /// </summary>
    static void CompileLevelRecords(ModPackage mod, ArchiveInventory inv, List<JsonElement>? levels,
                                    Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        foreach (var rec in levels ?? [])
        {
            if (rec.ValueKind != JsonValueKind.Object) continue;
            string? S(string k) => rec.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var code = S("code");
            if (code is null || code.Length != 3) continue;
            // the level's file name: the record's stem, else the name of the zip it ships
            var stem = S("stem");
            if (stem is null && rec.TryGetProperty("files", out var fl) && fl.ValueKind == JsonValueKind.Array)
                foreach (var f in fl.EnumerateArray())
                    if (f.GetString() is { } fs && fs.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) { stem = System.IO.Path.GetFileNameWithoutExtension(fs); break; }
            stem ??= S("name");
            if (string.IsNullOrWhiteSpace(stem)) continue;
            string dir = $"Scenes/Locations/{code}/";
            var key = new OverrideKey(dir + stem + ".zip", WholeFile);
            if (!items.ContainsKey(key) && S("source") is { } src)
            {
                if (LevelBaker is null)
                    throw new InvalidOperationException($"{mod.Id}: the level \"{S("name") ?? stem}\" is shipped as a Mod Studio source, and this launcher cannot build levels");
                log?.Invoke($"  {mod.Id}: building the level \"{S("name") ?? stem}\" from its source (first time only)…");
                items[key] = new Ovr(LevelBaker.Bake(mod, src, code, stem, inv.Root, log), mod.Id);
            }
            if (!items.ContainsKey(key)) continue;
            // the sound bank, from the player's own copy of the level it was made from
            if (S("audio_from") is { } af)
            {
                var parts = af.Split('/', 2);
                var from = parts.Length == 2 ? parts : ["TES", af];
                foreach (var ext in new[] { ".WAV", ".WHD" })
                {
                    var dst = new OverrideKey(dir + stem + ext, WholeFile);
                    if (items.ContainsKey(dst)) continue;           // the mod carries its own
                    var srcFile = AudioSource(inv.Root, from[0], from[1], ext);
                    if (srcFile is null) { log?.Invoke($"  {mod.Id}: no {ext} for \"{stem}\" in the game — it will play silent"); continue; }
                    items[dst] = new Ovr(File.ReadAllBytes(srcFile), mod.Id);
                }
            }
        }
    }

    /// <summary>
    /// A level's sound bank in the game. The Python studio's levels name the launcher's own test
    /// level (TES/test_level), which a plain install does not have: its audio IS C02's, so that is
    /// the fallback.
    /// </summary>
    static string? AudioSource(string root, string code, string stem, string ext)
    {
        foreach (var (c, s) in new[] { (code, stem), ("C02", "C02_LeavingHome_Main") })
        {
            var p = System.IO.Path.Combine(root, "Scenes", "Locations", c, s + ext);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public ModOverrides Compile(ModPackage mod, ArchiveInventory inv, Action<string>? log = null)
    {
        var items = new Dictionary<OverrideKey, Ovr>();

        if (mod.Kind == ModKind.Legacy)
        {
            // a legacy mod's zip mirrors the game folder: every entry replaces that whole file
            foreach (var e in mod.Entries)
            {
                if (e.EndsWith('/') || e.Equals("mod.json", StringComparison.OrdinalIgnoreCase)) continue;
                items[new OverrideKey(e.Replace('\\', '/'), WholeFile)] = new Ovr(mod.Read(e), mod.Id);
            }
            log?.Invoke($"  {mod.Id}: legacy, {items.Count} whole file(s)");
            return new ModOverrides { ModId = mod.Id, Items = items };
        }

        var ch = mod.Manifest?.changes;
        if (ch?.console_script is { Length: > 0 } cs)
        {
            items[new OverrideKey("console_autoexec.txt", WholeFile)] = new Ovr(mod.Read(cs), mod.Id);
            log?.Invoke($"  {mod.Id}: console script");
        }

        // custom levels travel as whole files and land in Scenes/Locations/<CODE>/
        int lv = 0;
        foreach (var e in mod.LevelFiles)
        {
            if (e.EndsWith('/')) continue;
            var rel = "Scenes/Locations/" + e["levels/".Length..];
            items[new OverrideKey(rel, WholeFile)] = new Ovr(mod.Read(e), mod.Id);
            lv++;
        }
        if (lv > 0) log?.Invoke($"  {mod.Id}: {lv} custom-level file(s)");
        CompileLevelRecords(mod, inv, ch?.levels, items, log);

        var texes = new List<TextureChange>(ch?.textures ?? []);
        // a model wears its own picture (an older mod names it only with the model)
        foreach (var (target, m) in ch?.meshes ?? [])
            if (MeshSlot.TryGetValue(target, out var slot) && !texes.Any(x => x.slot == slot)
                && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("layer_tex", out var l) && l.ValueKind == JsonValueKind.String
                && l.GetString() is { Length: > 0 } pic && mod.Entries.Contains(pic)) texes.Add(new(slot, pic));
        if (texes.Count > 0)
            CompileTextures(mod, inv, texes, items, log);

        if (ch?.unmirror is { Count: > 0 } sides)
            CompileUnmirror(mod, inv, sides, texes, ch.characters, items, log);

        if (ch?.meshes is { Count: > 0 } meshes)
            CompileMeshes(mod, inv, meshes, items, log);

        foreach (var (who, look) in ch?.characters ?? [])
            CompileCharacter(mod, inv, who, look, items, log);

        foreach (var (weapon, look) in ch?.weapons ?? [])
            CompileWeapon(mod, inv, weapon, look, items, log);

        CompileSounds(mod, ch?.sounds, items, log);

        return new ModOverrides { ModId = mod.Id, Items = items };
    }

    /// <summary>
    /// New sounds: each as a plain .wav of 16 bits at most at the game's fastest rate (so that this is done once, here), to be
    /// put into the game copy by <see cref="SoundSwap"/>. One that cannot be read is left out and said, not the whole mod.
    /// </summary>
    static void CompileSounds(ModPackage mod, List<SoundChange>? sounds, Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        int n = 0;
        foreach (var s in sounds ?? [])
        {
            if (string.IsNullOrWhiteSpace(s.name) || string.IsNullOrWhiteSpace(s.file)) continue;
            try
            {
                var p = Wav.Read(mod.Read(s.file));
                if (p.Rate > Wav.MaxRate) p = Wav.Resample(p, Wav.MaxRate);
                items[SoundSwap.Key(s.name)] = new Ovr(Wav.Write(p), mod.Id);
                n++;
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or FileNotFoundException)
            {
                log?.Invoke($"  {mod.Id}: the new sound for {s.name} was left out: {e.Message}");
            }
        }
        if (n > 0) log?.Invoke($"  {mod.Id}: {n} new sound(s)");
    }

    /// <summary>One more change to a file of a level: on top of those the mod already makes to it.</summary>
    static void Put(Dictionary<OverrideKey, Ovr> items, OverrideKey k, Ovr v) =>
        items[k] = items.TryGetValue(k, out var had) ? had.Then(v, out _) : v;

    /// <summary>What a level's archive keeps under this ending (".prm"), and that entry's name.</summary>
    static (string Name, byte[] Bytes)? Inside(ZipArchive zip, string ending)
    {
        if (zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) is not { } e) return null;
        using var s = e.Open(); using var ms = new MemoryStream((int)e.Length);
        s.CopyTo(ms);
        return (e.FullName, ms.ToArray());
    }

    /// <summary>What has to be on its own in a level before this mod's changes to it (<see cref="OwnItems"/>): the level's files that change by it.</summary>
    static void PutOwn(Dictionary<OverrideKey, Ovr> items, string rel, ZipArchive zip, OwnItems own, int which, string modId)
    {
        foreach (var ending in own.Changed)
            if (zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) is { } e)
                lock (items) Put(items, new OverrideKey(rel, e.FullName), new Ovr(Array.Empty<Edit>(), modId) { Own = which });
    }

    /// <summary>⚠ 3*tris must stay under the u16 index-count field.</summary>
    public const int MaxTris = 21500;

    /// <summary>Shun's bow is NOT uniformly bone 0, unlike the backpack.</summary>
    public const int ShunBowBone = 6;

    static readonly double[][] HammerAffine =
        [[0.34103, 0.0, -0.0], [0.0, 0.341029, 0.0], [0.0, 0.0, 0.341031],
         [-7.778398, -28.649205, -0.153522]];
    static readonly double[][] FluteAffine =
        [[-0.1736059, 0.6961182, 0.6966421], [0.9848123, 0.1227489, 0.1228342],
         [-0.0000023, -0.7073911, 0.7067868], [12.181647, -2.596693, -5.316688]];
    static readonly double[][] SpearAffine =
        [[1.0, 0.0, 0.0], [0.0, 1.0, 0.0], [0.0, 0.0, 1.0], [0.0, 0.0, 0.0]];

    /// <summary>
    /// A mesh swap: the OBJ replaces the target's geometry in every level that carries it.
    /// </summary>
    /// <remarks>
    /// ⚠ Each target needs its OWN chunk-space transform. Reusing the sword's (which is
    /// chunk-307-specific) for the hammer and flute is what put imported models at the wrong place
    /// and size in game, even though they looked right in the studio.
    /// </remarks>
    static void CompileMeshes(ModPackage mod, ArchiveInventory inv,
                              Dictionary<string, JsonElement> meshes,
                              Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        // load + decimate once, not once per level
        var geo = new Dictionary<string, (List<ObjVert> V, List<int> T)>();
        foreach (var (target, entry) in meshes)
        {
            string? objArc = entry.ValueKind == JsonValueKind.Object &&
                             entry.TryGetProperty("obj", out var o) ? o.GetString() : null;
            if (objArc is null) throw new NotPortedException($"{mod.Id}: mesh target \"{target}\" has no obj");
            var (v, t) = Prm.LoadObj(Encoding.UTF8.GetString(mod.Read(objArc)));
            // ⚠ a double-sided target emits every triangle in BOTH windings at bake time, so its
            // index count doubles — halve the budget going in rather than overflow the u16 field
            int budget = target == "hammer" ? MaxTris / 2 : MaxTris;
            (v, t) = Prm.Decimate(v, t, budget);
            geo[target] = (v, t);
            log?.Invoke($"  {mod.Id}: {target} {v.Count}v / {t.Count / 3}t");
        }

        var found = new System.Collections.Concurrent.ConcurrentBag<(OverrideKey, Ovr)>();

        Parallel.ForEach(inv.Archives, rel =>
        {
            string full = Path.Combine(inv.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            byte[]? prm = null; string? prmEntry = null;
            OwnItems? own = null;
            ZipArchive zip;
            try { zip = ZipFile.OpenRead(full); } catch { return; }
            using var _ = zip;
            try
            {
                if (Inside(zip, ".prm") is not { } p) return;
                (prmEntry, prm) = p;
            }
            catch { return; }

            var chunks = ChunkFinder.Locate(prm);
            if (chunks.Problem is not null) { log?.Invoke($"    {rel} :: {chunks.Problem}"); return; }
            // ⚠ Shun's bow is the samurai's bows: it has to be his own before it is made into something else
            if (geo.ContainsKey("shunbow") && chunks.ShunBow is not null)
            {
                try { own = OwnItems.Build(ending => ending == ".prm" ? prm : Inside(zip, ending)?.Bytes, OwnItems.BowModel); }
                catch (Exception ex) { log?.Invoke($"    {rel} :: shunbow: {ex.Message}"); }
                prm = own?.File(".prm", prm) ?? prm;
            }
            bool touched = false;
            var stock = prm;

            foreach (var (target, g) in geo)
            {
                try
                {
                    switch (target)
                    {
                        case "sword":
                            if (chunks.Blade is null || chunks.SheathVertex is null) continue;
                            // ⚠ the game swaps to a SEPARATE flat "glow blade" card during attack
                            // frames; patching only the blade leaves it vanilla and the weapon
                            // appears to revert mid-swing
                            var swTargets = new List<(int, int)> { Pair(chunks.Blade.Value) };
                            if (chunks.Glow is not null) swTargets.Add(Pair(chunks.Glow.Value));
                            prm = Prm.PatchPrm(prm!, g.V, g.T, swTargets, [chunks.SheathVertex.Value]);
                            break;
                        case "pack":
                            if (chunks.Pack is null) continue;
                            prm = Prm.PatchPrmPack(prm!, g.V, g.T, [Pair(chunks.Pack.Value)]);
                            break;
                        case "hammer":
                            if (chunks.Hammer is null) continue;
                            prm = Prm.PatchPrm(prm!, g.V, g.T, [Pair(chunks.Hammer.Value.Head)],
                                               chunks.Hammer.Value.Hide,
                                               Prm.MakeToChunk(HammerAffine), doubleSided: true);
                            break;
                        case "suzumeweapon":
                            if (chunks.Flute is null) continue;
                            prm = Prm.PatchPrm(prm!, g.V, g.T, [Pair(chunks.Flute.Value)], null,
                                               Prm.MakeToChunk(FluteAffine));
                            break;
                        case "kunoichispear":
                            if (chunks.KunoichiSpear is null) continue;
                            var ks = chunks.KunoichiSpear.Value;
                            prm = Prm.PatchPrm(prm!, g.V, g.T, [Pair(ks.Blade)],
                                               ks.Handle is null ? null : [ks.Handle.Value.Vertex],
                                               Prm.MakeToChunk(SpearAffine));
                            break;
                        case "shunbow":
                            if (chunks.ShunBow is null) continue;
                            var sb = chunks.ShunBow.Value;
                            if (own?.Copy(sb.Main.Vertex) is not { } bowPoints || own.Copy(sb.Main.Index) is not { } bowTris)
                            { log?.Invoke($"    {rel} :: shunbow left alone: it is the samurai's bow as well here"); continue; }
                            prm = Prm.PatchPrmPack(prm!, g.V, g.T, [(bowPoints, bowTris)],
                                                   sb.Piece2 is { } p2 && own.Copy(p2.Vertex) is { } piece2 ? [piece2] : null,
                                                   ShunBowBone);
                            break;
                        default:
                            throw new NotPortedException($"{mod.Id}: unknown mesh target \"{target}\"");
                    }
                    touched = true;
                    log?.Invoke($"    {rel} :: {target}");
                }
                catch (NotPortedException) { throw; }
                catch (Exception ex) { log?.Invoke($"    {rel} :: {target} skipped ({ex.Message})"); }
            }

            // ⚠ the chunks that changed, not edits at fixed offsets: PatchPrm APPENDS buffers and rewrites the
            // TOC, so offsets move. And not the whole new PRM: another mod's model may be in the same level.
            if (!touched) return;
            found.Add((new OverrideKey(rel, prmEntry!), (PrmChunks.Diff(stock, prm!) is { } diff ? new Ovr(diff, mod.Id) : new Ovr(prm!, mod.Id)) with { Own = own is null ? 0 : OwnItems.BowModel }));
            if (own is not null) PutOwn(items, rel, zip, own, OwnItems.BowModel, mod.Id);
        });

        foreach (var (k, v) in found) Put(items, k, v);
        log?.Invoke($"  {mod.Id}: {found.Count} level PRM(s) patched");

        static (int, int) Pair(ChunkPair p) => (p.Vertex, p.Index);
    }

    /// <summary>One ninja made to look like another character, in every level they are in: the model and the picture.</summary>
    static void CompileCharacter(ModPackage mod, ArchiveInventory inv, string who, string look,
                                 Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        CharacterSkin skin;
        // a look the mod brings itself (Mod Studio: a model of the maker's own as Hiro's body)
        if (look.StartsWith("file:", StringComparison.Ordinal))
        {
            var arc = look[5..];
            if (!mod.Entries.Contains(arc)) throw new InvalidDataException($"{mod.Id}: {who}'s look {arc} is not in the mod");
            skin = CharacterSkin.Load(mod.Read(arc));
            look = $"the mod's own model ({arc})";
        }
        else
        {
            if (CharacterSkins is null) throw new InvalidOperationException($"{mod.Id}: this launcher cannot dress {who} as {look}");
            skin = CharacterSkins(who, look, inv.Root);
        }
        var mips = new System.Collections.Concurrent.ConcurrentDictionary<(bool, int, int), byte[]>();
        var dull = new Rgba(4, 4);
        var found = new System.Collections.Concurrent.ConcurrentBag<(OverrideKey, Ovr)>();

        Parallel.ForEach(inv.Archives, rel =>
        {
            try
            {
                using var zip = ZipFile.OpenRead(Path.Combine(inv.Root, rel.Replace('/', Path.DirectorySeparatorChar)));
                ZipArchiveEntry? One(string ext) => zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
                byte[] Bytes(ZipArchiveEntry e)
                {
                    using var s = e.Open(); using var ms = new MemoryStream((int)e.Length);
                    s.CopyTo(ms); return ms.ToArray();
                }
                var (pe, me, te) = (One(".prm"), One(".mat"), One(".tex"));
                if (pe is null || me is null) return;
                var chunks = CharacterSwap.Patch(Bytes(pe), Bytes(me), skin, s => log?.Invoke($"    {rel} :: {s}"));
                if (chunks.Length == 0) return;
                found.Add((new OverrideKey(rel, pe.FullName), new Ovr(chunks, mod.Id)));
                if (te is not null)
                {
                    var tex = Bytes(te);
                    var (edits, n, _) = Tex.PlanDxt1(tex, skin.PictureName, skin.Picture, (w, h) => mips.GetOrAdd((false, w, h), _ => Tex.EncodeDxt1(skin.Picture.Resize(w, h))));
                    // the second picture of that name says where the ninja SHINES, laid out for their own model
                    var (shine, _, _) = Tex.PlanDxt1(tex, skin.PictureName, dull, (w, h) => mips.GetOrAdd((true, w, h), _ => Tex.EncodeDxt1(dull.Resize(w, h))), nth: 1);
                    edits.AddRange(shine);
                    found.Add((new OverrideKey(rel, te.FullName), new Ovr(edits.ToArray(), mod.Id)));
                }
                log?.Invoke($"    {rel} :: {who} -> {look}, {chunks.Length} chunk(s)");
            }
            catch (Exception ex) { log?.Invoke($"    {rel} :: {who} left alone ({ex.Message})"); }
        });
        foreach (var (k, v) in found) Put(items, k, v);
        log?.Invoke($"  {mod.Id}: {who} -> {look} in {found.Count(f => f.Item1.Entry.EndsWith(".prm", StringComparison.OrdinalIgnoreCase))} level(s)");
    }

    /// <summary>
    /// Ninjas whose two sides each have their own half of the picture (<see cref="Unmirror"/>), in every level they are in: their
    /// meshes cut down the middle, and the level's pictures of them laid out as the sheet (where they shine always; their colours
    /// when the mod brings none, so that they look as they did).
    /// </summary>
    static void CompileUnmirror(ModPackage mod, ArchiveInventory inv, List<string> who, List<TextureChange> texes,
                                Dictionary<string, string>? characters, Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        var want = new List<(string Who, string Picture, bool Colours)>();
        foreach (var w in who.Distinct(StringComparer.Ordinal))
        {
            if (!Unmirror.Slots.TryGetValue(w, out var slot)) { log?.Invoke($"  {mod.Id}: \"{w}\" is no ninja whose picture can be made two-sided"); continue; }
            // (a ninja who wears another character's model wears its picture too)
            if (characters?.ContainsKey(w) == true) { log?.Invoke($"  {mod.Id}: {w} wears another model in this mod, kept as it is"); continue; }
            want.Add((w, SlotTex[slot], !texes.Any(t => t.slot == slot)));
        }
        if (want.Count == 0) return;
        var found = new System.Collections.Concurrent.ConcurrentBag<(OverrideKey, Ovr)>();
        Parallel.ForEach(inv.Archives, rel =>
        {
            try
            {
                using var zip = ZipFile.OpenRead(Path.Combine(inv.Root, rel.Replace('/', Path.DirectorySeparatorChar)));
                ZipArchiveEntry? One(string ext) => zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
                byte[] Bytes(ZipArchiveEntry e)
                {
                    using var s = e.Open(); using var ms = new MemoryStream((int)e.Length);
                    s.CopyTo(ms); return ms.ToArray();
                }
                var (pe, me, te) = (One(".prm"), One(".mat"), One(".tex"));
                if (pe is null || me is null || te is null) return;
                byte[] prm = Bytes(pe), mat = Bytes(me), tex = Bytes(te);
                var chunks = new List<ChunkEdit>();
                var edits = new List<Edit>();
                foreach (var (w, picture, colours) in want)
                {
                    var c = Unmirror.Patch(prm, mat, tex, picture, s => log?.Invoke($"    {rel} :: {s}"));
                    if (c.Length == 0) continue;
                    chunks.AddRange(c);
                    edits.AddRange(Unmirror.Pictures(tex, picture, colours));
                    log?.Invoke($"    {rel} :: {w}: a side of the picture each, {c.Length} chunk(s)");
                }
                if (chunks.Count > 0) found.Add((new OverrideKey(rel, pe.FullName), new Ovr([.. chunks], mod.Id)));
                if (edits.Count > 0) found.Add((new OverrideKey(rel, te.FullName), new Ovr([.. edits], mod.Id)));
            }
            catch (Exception ex) { log?.Invoke($"    {rel} :: {string.Join(", ", want.Select(w => w.Who))} kept mirrored ({ex.Message})"); }
        });
        foreach (var (k, v) in found) Put(items, k, v);
        log?.Invoke($"  {mod.Id}: {string.Join(", ", want.Select(w => w.Who))} two-sided in {found.Count(f => f.Item1.Entry.EndsWith(".prm", StringComparison.OrdinalIgnoreCase))} level(s)");
    }

    /// <summary>One ninja's weapon made into one somebody else in the game carries, in every level.</summary>
    static void CompileWeapon(ModPackage mod, ArchiveInventory inv, string weapon, string look,
                              Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        if (ClawSwap.For(weapon) is { } hands) { CompileClaws(mod, inv, hands, look, items, log); return; }
        if (WeaponSkins is null) throw new InvalidOperationException($"{mod.Id}: this launcher cannot make a {weapon} into a {look}");
        var skin = WeaponSkins(weapon, look, inv.Root);
        var found = new System.Collections.Concurrent.ConcurrentBag<(OverrideKey, Ovr)>();
        Parallel.ForEach(inv.Archives, rel =>
        {
            try
            {
                using var zip = ZipFile.OpenRead(Path.Combine(inv.Root, rel.Replace('/', Path.DirectorySeparatorChar)));
                ZipArchiveEntry? One(string ext) => zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
                byte[] Bytes(ZipArchiveEntry e)
                {
                    using var s = e.Open(); using var ms = new MemoryStream((int)e.Length);
                    s.CopyTo(ms); return ms.ToArray();
                }
                var (pe, me) = (One(".prm"), One(".mat"));
                if (pe is null || me is null) return;
                var chunks = WeaponSwap.Patch(Bytes(pe), Bytes(me), weapon, skin, s => log?.Invoke($"    {rel} :: {s}"));
                if (chunks.Length == 0) return;
                found.Add((new OverrideKey(rel, pe.FullName), new Ovr(chunks, mod.Id)));
                log?.Invoke($"    {rel} :: {weapon} -> {look}, {chunks.Length} chunk(s)");
            }
            catch (Exception ex) { log?.Invoke($"    {rel} :: {weapon} left alone ({ex.Message})"); }
        });
        foreach (var (k, v) in found) Put(items, k, v);
        log?.Invoke($"  {mod.Id}: {weapon} -> {look} in {found.Count} level(s)");
    }

    /// <summary>
    /// A ninja with a weapon in each hand (Tora instead of his claws, Shun instead of his bow), in every level they are
    /// in: their model, and their pictures with room made for the weapon's. A mod may bring their picture as it is
    /// painted (<c>tora.png</c>, <c>shun.png</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ BOTH OR NEITHER: their points are made for the squeezed picture, so a level whose picture cannot be changed
    /// keeps their model too. And Shun's bow goes with it or he stays as he is: a bow and a dagger in one hand.
    /// <para>
    /// ⚠ Shun's bow is the samurai archers' bow (one model): where they share it, his is made his own first
    /// (<see cref="OwnItems"/>, as a bow of another shape is), and only his own copy goes.
    /// </para>
    /// </remarks>
    static void CompileClaws(ModPackage mod, ArchiveInventory inv, ClawSwap.Hands hands, string look,
                             Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        if (ClawSkins is null) throw new InvalidOperationException($"{mod.Id}: this launcher cannot put a {look} in {hands.Who}'s hands");
        var skin = ClawSkins(hands.Weapon, look, inv.Root);
        if (mod.Entries.Contains($"{hands.Part}.png")) skin = skin.WithBody(Png.Decode(mod.Read($"{hands.Part}.png")));
        var mips = new System.Collections.Concurrent.ConcurrentDictionary<(bool, int, int), byte[]>();
        var found = new System.Collections.Concurrent.ConcurrentBag<(OverrideKey, Ovr)>();
        var owned = new System.Collections.Concurrent.ConcurrentBag<(string Rel, string Zip, OwnItems Own)>();
        Parallel.ForEach(inv.Archives, rel =>
        {
            try
            {
                string full = Path.Combine(inv.Root, rel.Replace('/', Path.DirectorySeparatorChar));
                using var zip = ZipFile.OpenRead(full);
                ZipArchiveEntry? One(string ext) => zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
                byte[] Bytes(ZipArchiveEntry e)
                {
                    using var s = e.Open(); using var ms = new MemoryStream((int)e.Length);
                    s.CopyTo(ms); return ms.ToArray();
                }
                var (pe, me, te) = (One(".prm"), One(".mat"), One(".tex"));
                if (pe is null || me is null) return;
                var prm = Bytes(pe);
                var mat = Bytes(me);
                if (Character.Find(prm, mat, hands.Material).Count == 0) return;
                OwnItems? own = null;
                var gone = new List<ChunkEdit>();
                if (hands.Bow)
                {
                    var bow = ChunkFinder.Locate(prm);
                    if (bow.Problem is not null) { log?.Invoke($"    {rel} :: {hands.Who} left alone ({bow.Problem})"); return; }
                    if (bow.ShunBow is { } sb)
                    {
                        int[] pieces = sb.Piece2 is { } p2 ? [sb.Main.Vertex, p2.Vertex] : [sb.Main.Vertex];
                        byte[]? File(string ending) => ending == ".prm" ? prm : One(ending) is { } e ? Bytes(e) : null;
                        switch (OwnItems.BowHisAlone(File))
                        {
                            case true:
                                gone.AddRange(pieces.Select(c => ClawSwap.Gone(prm, c)));
                                break;
                            case false:
                                own = OwnItems.Build(File, OwnItems.BowModel);
                                if (own is null || pieces.Any(c => own.Copy(c) is null))
                                { log?.Invoke($"    {rel} :: {hands.Who} left alone (his bow is the samurai's as well here, and could not be made his own)"); return; }
                                prm = own.File(".prm", prm);
                                gone.AddRange(pieces.Select(c => ClawSwap.Gone(prm, own.Copy(c)!.Value)));
                                break;
                            default:
                                log?.Invoke($"    {rel} :: {hands.Who} left alone (his bow is there, but not as an object of his)");
                                return;
                        }
                    }
                }
                var chunks = ClawSwap.Patch(prm, mat, hands, skin, s => log?.Invoke($"    {rel} :: {s}"));
                if (chunks.Length == 0) return;
                if (te is null) { log?.Invoke($"    {rel} :: {hands.Who} left alone (no pictures)"); return; }
                var tex = Bytes(te);
                var (edits, n, _) = Tex.PlanDxt1(tex, hands.Picture, skin.Picture, (w, h) => mips.GetOrAdd((false, w, h), _ => Tex.EncodeDxt1(skin.Picture.Resize(w, h))));
                var (shine, _, _) = Tex.PlanDxt1(tex, hands.Picture, skin.Shine, (w, h) => mips.GetOrAdd((true, w, h), _ => Tex.EncodeDxt1(skin.Shine.Resize(w, h))), nth: 1);
                if (n == 0) { log?.Invoke($"    {rel} :: {hands.Who} left alone (the picture is not one that can be changed)"); return; }
                edits.AddRange(shine);
                found.Add((new OverrideKey(rel, pe.FullName), new Ovr(chunks.Concat(gone).ToArray(), mod.Id) { Own = own is null ? 0 : OwnItems.BowModel }));
                found.Add((new OverrideKey(rel, te.FullName), new Ovr(edits.ToArray(), mod.Id)));
                if (own is not null) owned.Add((rel, full, own));
                log?.Invoke($"    {rel} :: {hands.Weapon} -> {look}, {chunks.Length} chunk(s){(gone.Count > 0 ? $", bow gone{(own is null ? "" : " (his own copy)")}" : "")}");
            }
            catch (Exception ex) { log?.Invoke($"    {rel} :: {hands.Who} left alone ({ex.Message})"); }
        });
        foreach (var (k, v) in found) Put(items, k, v);
        foreach (var (rel, full, own) in owned)
        {
            using var zip = ZipFile.OpenRead(full);
            PutOwn(items, rel, zip, own, OwnItems.BowModel, mod.Id);
        }
        log?.Invoke($"  {mod.Id}: {hands.Weapon} -> {look} in {found.Count(f => f.Item1.Entry.EndsWith(".prm", StringComparison.OrdinalIgnoreCase))} level(s)");
    }

    /// <summary>
    /// A reskin: the PNG becomes DXT1 mips spliced into the level's TEX blob, in every level that
    /// carries that texture — which is the whole shape of the problem, since the engine compiles a
    /// shared asset per level.
    /// </summary>
    static void CompileTextures(ModPackage mod, ArchiveInventory inv, List<TextureChange> texes,
                                Dictionary<OverrideKey, Ovr> items, Action<string>? log)
    {
        var wanted = new List<(string resource, Rgba img, string slot)>();
        // ⚠ what others in the game are drawn with as well: painted on a copy that only the ninja's own thing wears
        var mine = new Dictionary<string, Rgba>(StringComparer.Ordinal);
        int which = 0;
        foreach (var t in texes)
        {
            if (!SlotTex.TryGetValue(t.slot, out var resource))
                throw new NotPortedException($"{mod.Id}: unknown reskin slot \"{t.slot}\"");
            var img = Png.Decode(mod.Read(t.file));
            if (CutOutSlots.Contains(t.slot)) img = img.CutOut();
            if (OwnItems.Bit(t.slot) is var bit and not 0) { mine[t.slot] = img; which |= bit; }
            else wanted.Add((resource, img, t.slot));
        }

        // ⚠ THE DOMINANT COST, CACHED ONCE. The same reskin is compiled into every level's TEX, so
        // without this the identical mip pyramid is DXT-encoded ~22 times. The Python baker calls
        // this out as the single biggest bake expense. Keyed by slot and mip size, shared across
        // every level archive, and thread-safe because the archives are done in parallel.
        var mips = new System.Collections.Concurrent.ConcurrentDictionary<(string, int, int), byte[]>();
        byte[] Mip(string slot, Rgba img, int w, int h) =>
            mips.GetOrAdd((slot, w, h), _ => Apart(slot, Tex.EncodeDxt1(img.Resize(w, h), clear: CutOutSlots.Contains(slot))));

        var found = new System.Collections.Concurrent.ConcurrentBag<(OverrideKey, Ovr)>();
        int scanned = 0;

        Parallel.ForEach(inv.Archives, rel =>
        {
            string full = Path.Combine(inv.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            List<ZipArchiveEntry> texEntries;
            ZipArchive zip;
            try { zip = ZipFile.OpenRead(full); } catch { return; }
            using (zip)
            {
                texEntries = zip.Entries
                    .Where(e => e.FullName.EndsWith(".TEX", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var te in texEntries)
                {
                    byte[] data;
                    using (var s = te.Open())
                    using (var ms = new MemoryStream((int)te.Length)) { s.CopyTo(ms); data = ms.ToArray(); }
                    Interlocked.Increment(ref scanned);

                    // parsed ONCE per blob, not once per slot: this is a 78 MB scan
                    var records = Tex.Parse(data);
                    var edits = new List<Edit>();
                    foreach (var (resource, img, slot) in wanted)
                    {
                        // a level that does not carry this asset is skipped, exactly as the Python
                        // baker skips it — most levels have no Shun in them
                        if (!records.Any(e => e.Name.Contains(resource, StringComparison.Ordinal)
                                           && e.Format == "DXT1")) continue;
                        var (ed, n, _) = Tex.PlanDxt1(data, resource, img, (w, h) => Mip(slot, img, w, h));
                        edits.AddRange(ed);
                        log?.Invoke($"    {rel} :: {te.FullName} — {slot} -> {resource}, {n} mip(s)");
                    }
                    if (which != 0 && te == texEntries[0])
                        try
                        {
                            if (OwnItems.Build(ending => ending == ".tex" ? data : Inside(zip, ending)?.Bytes, which) is { } own)
                            {
                                foreach (var pic in own.Pictures)
                                {
                                    var img = mine[pic.Slot];
                                    edits.AddRange(Tex.PlanEntry(pic.Entry, img, (w, h) => Mip(pic.Slot, img, w, h)).Select(e => e with { In = pic.Key }));
                                    log?.Invoke($"    {rel} :: {te.FullName} — {pic.Key}, its own");
                                }
                                PutOwn(items, rel, zip, own, which, mod.Id);
                            }
                        }
                        catch (Exception ex) { log?.Invoke($"    {rel} :: {string.Join(", ", mine.Keys)} left alone ({ex.Message})"); }
                    // the edits, not the 78 MB result: see Ovr and Tex.PlanDxt1
                    if (edits.Count > 0)
                        found.Add((new OverrideKey(rel, te.FullName), new Ovr(edits.ToArray(), mod.Id)));
                }
            }
        });

        foreach (var (k, v) in found) Put(items, k, v);
        log?.Invoke($"  {mod.Id}: {found.Count} archive TEX blob(s) patched " +
                    $"(of {scanned} scanned), {mips.Count} distinct mip(s) encoded, " +
                    $"{found.Sum(f => f.Item2.Weight) / 1024} KB of edits");
    }

    /// <summary>
    /// Hiro's holster's picture, never quite his sword's: one dot of it is another. ⚠ A picture in the running game is known by
    /// what is in it (<see cref="LiveLooksFile.Picture"/>), and a sword and its holster mostly come in the same one: the two are
    /// picked apart in the Inventory, so changing one would change the other.
    /// </summary>
    static byte[] Apart(string slot, byte[] dxt1)
    {
        // (the first dot's two bits: the other of the block's two colours)
        if (slot == "Holster" && dxt1.Length >= 8) dxt1[4] = (byte)(dxt1[4] & ~3 | ((dxt1[4] & 1) == 0 ? 1 : 0));
        return dxt1;
    }

    /// <summary>
    /// The pictures the game draws see-through (clear texels, the way DXT1 has them): a mod's is cut out (<see cref="Rgba.CutOut"/>)
    /// and written with its clear texels (the author 2026-12-21: Suzume's sign had a "black outline where it should be transparent").
    /// </summary>
    /// <remarks>
    /// Measured in the game's own (C12): Hat_Sign_01 is 79% clear. Club_Samurai_Large_02_WPN (Hammer2) is 39% "clear" but EVERY
    /// block of it is written that way, which reads as where it shines rather than holes, so it is left solid; the ninjas'
    /// own pictures are 0-4% (stray texels).
    /// </remarks>
    public static readonly HashSet<string> CutOutSlots = new(StringComparer.Ordinal) { "HatSign" };

    /// <summary>Entry name meaning "this override replaces the whole file, not an entry in it".</summary>
    public const string WholeFile = "*";

    /// <summary>
    /// Reskin slot (what Mod Studio offers) to the game's own texture resource name.
    /// Ported from the Python baker's SLOT_TEX, including the notes that were paid for:
    /// <list type="bullet">
    /// <item>⚠ Shun is <c>Sniper_01</c> internally — the in-game name and the texture name differ.</item>
    /// <item>⚠ The weapons, the hat and the pack are everybody's pictures: a mod paints the ninja's own
    /// copy of them (<see cref="OwnItems"/>).</item>
    /// </list>
    /// </summary>
    public static readonly Dictionary<string, string> SlotTex = new(StringComparer.Ordinal)
    {
        ["Hiro"]                = "Characters/Ninja/MiniNinja01",
        ["Sword"]               = "Weapons/Sword_Ninja_01_WPN_LN",
        ["Hat"]                 = "Characters/Ninja/Hat_01",
        ["Pack"]                = "Characters/Ninja/Hiro_Scroll_01",
        ["Blowpipe"]            = "Weapons/Blowpipe_Ninja_01_WPN",
        ["Hammer"]              = "Weapons/Club_Samurai_Large_01_WPN_LN",
        ["KunoichiSpear"]       = "Weapons/Sword_Ninja_01_WPN_LN",
        ["KunoichiSpearHandle"] = "Weapons/Bow_Ninja_01_WPN_LN",
        ["ShunBow"]             = "Weapons/Bow_Ninja_01_WPN_LN",
        ["ShunBow2"]            = "Weapons/Sword_Ninja_01_WPN_LN",
        ["Master"]              = "Characters/Ninja/Master",
        ["Futo"]                = "Characters/Ninja/Futo_01",
        ["Suzume"]              = "Characters/Ninja/Suzume",
        ["Tora"]                = "Characters/Ninja/Tora",
        ["Kunoichi"]            = "Characters/Ninja/Kunoichi_01",
        ["Shun"]                = "Characters/Ninja/Sniper_01",
        ["Holster"]             = "Weapons/Sword_Ninja_01_WPN_LN",
        ["HatSign"]             = "Characters/Ninja/Hat_Sign_01",
        ["Hammer2"]             = "Weapons/Club_Samurai_Large_02_WPN",
    };

    /// <summary>Which slot a model's own picture paints.</summary>
    static readonly Dictionary<string, string> MeshSlot = new(StringComparer.Ordinal)
    {
        ["sword"] = "Sword", ["hammer"] = "Hammer", ["suzumeweapon"] = "Blowpipe",
        ["kunoichispear"] = "KunoichiSpear", ["shunbow"] = "ShunBow", ["pack"] = "Pack",
    };
}

// ─────────────────────────────────────────────────────────────────────────────────────────────

internal sealed class CacheIndex
{
    public Dictionary<string, string> Keys { get; set; } = new();   // cacheKey -> file name
}

/// <summary>
/// Compiled mods, kept on disk and keyed by content.
/// <para>
/// ⚠ THIS IS WHAT MAKES "ENABLE TEN MODS" CHEAP. The expensive work is per mod and does not depend
/// on which other mods are on, so it is done once ever and then read back. The key includes the
/// archive-inventory fingerprint, so installing a custom level correctly invalidates only what has
/// to be rebuilt rather than everything.
/// </para>
/// </summary>
public sealed class CompileCache(string dir, IModCompiler compiler)
{
    // ⚠ "m2": models kept by a launcher that shipped without level_chunk_refs.json went into no level at all.
    // "m3": a model is kept as the chunks it changes, so two mods' models can be in one level
    // "o": what else in the game looks like the ninjas' things no longer changes with them (OwnItems)
    string Key(ModPackage m, ArchiveInventory inv) =>
        $"{m.Id}.{m.ContentHash}.{inv.Fingerprint}.v{compiler.Version}" + (m.Manifest?.changes?.meshes is { Count: > 0 } ? WithModels : "")
        + (m.Manifest?.changes is { } c && (c.meshes is { Count: > 0 } || c.textures is { Count: > 0 }) ? WithOwn : "")
        // "h1": the holster's picture is told from the sword's (ModCompiler.Apart)
        + (m.Manifest?.changes?.textures?.Any(t => t.slot == "Holster") == true ? "h1" : "")
        // "s1": new sounds (a launcher from before them kept this mod without them)
        + (m.Manifest?.changes?.sounds is { Count: > 0 } ? "s1" : "")
        // "c1": the hat sign is see-through where it should be (ModCompiler.CutOutSlots)
        + (m.Manifest?.changes?.textures?.Any(t => ModCompiler.CutOutSlots.Contains(t.slot)) == true ? "c1" : "")
        // "u": ninjas with a side of their picture each (Unmirror)
        + (m.Manifest?.changes?.unmirror is { Count: > 0 } ? $"u{Unmirror.Version}" : "");

    const string WithModels = "m3";
    static readonly string WithOwn = $"o{OwnItems.Version}";

    string PathFor(ModPackage m, ArchiveInventory inv) => Path.Combine(dir, Key(m, inv) + ".ovr");

    public bool IsCached(ModPackage m, ArchiveInventory inv) => File.Exists(PathFor(m, inv));

    public ModOverrides Get(ModPackage m, ArchiveInventory inv, Action<string>? log = null)
    {
        var p = PathFor(m, inv);
        if (File.Exists(p))
        {
            try { var o = ReadFile(p, m.Id); log?.Invoke($"  {m.Id}: cache hit ({o.Items.Count} override(s))"); return o; }
            catch { try { File.Delete(p); } catch { } }    // corrupt entry: rebuild rather than fail
        }
        var ovr = compiler.Compile(m, inv, log);
        Directory.CreateDirectory(dir);
        WriteFile(p + ".part", ovr);
        File.Move(p + ".part", p, true);
        return ovr;
    }

    /// <summary>Drop cache files for mods or inventories that no longer exist.</summary>
    public int Prune(IEnumerable<string> liveKeys)
    {
        if (!Directory.Exists(dir)) return 0;
        var live = liveKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*.ovr"))
            if (!live.Contains(Path.GetFileNameWithoutExtension(f)))
            { try { File.Delete(f); n++; } catch { } }
        return n;
    }

    public string KeyOf(ModPackage m, ArchiveInventory inv) => Key(m, inv);

    /// <summary>What was kept under <paramref name="key"/> (<see cref="KeyOf"/>), or null when it is not kept any more.</summary>
    public ModOverrides? Kept(string key, string modId)
    {
        var p = Path.Combine(dir, key + ".ovr");
        try { return File.Exists(p) ? ReadFile(p, modId) : null; } catch { return null; }
    }

    /// <summary>
    /// Delete what nothing can read any more: kept for a mod that is gone or has changed since, by an older
    /// launcher, or for other levels than the game has now. (Nobody ever did: it was 5 GB on the author's PC.)
    /// </summary>
    /// <remarks>
    /// A mod that is switched off keeps its newest one, so switching it back on is quick. ⚠ Which one that is goes by
    /// its name and its age: knowing for sure takes reading every mod there is, and this runs at every launch.
    /// </remarks>
    /// <param name="used">What this launch read (<see cref="KeyOf"/>).</param>
    /// <param name="mods">Every mod there is, switched on or not (<see cref="ModPackage.Id"/>).</param>
    public (int Files, long Bytes) Tidy(IEnumerable<string> used, IEnumerable<string> mods, ArchiveInventory inv)
    {
        if (!Directory.Exists(dir)) return (0, 0);
        var now = used.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var here = mods.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string v = "v" + compiler.Version;
        string[] current = [v, v + WithModels, v + WithOwn, v + WithModels + WithOwn];

        // <mod>.<what was in it>.<the game's levels>.<version>, and a mod's name may have dots in it
        static string ModOf(string key) => key.Split('.') is { Length: > 3 } p ? string.Join('.', p[..^3]) : key;
        bool Good(string key) => key.Split('.') is { Length: > 3 } p && p[^2] == inv.Fingerprint && current.Contains(p[^1]);

        int n = 0; long bytes = 0;
        void Delete(FileInfo f) { long size = f.Length; try { f.Delete(); n++; bytes += size; } catch { } }
        foreach (var f in new DirectoryInfo(dir).GetFiles("*.ovr.part")) Delete(f);          // a launch that was cut short
        foreach (var mod in new DirectoryInfo(dir).GetFiles("*.ovr").GroupBy(f => ModOf(KeyIn(f)), StringComparer.OrdinalIgnoreCase))
        {
            var keep = mod.FirstOrDefault(f => now.Contains(KeyIn(f)))
                       ?? (here.Contains(mod.Key) ? mod.Where(f => Good(KeyIn(f))).MaxBy(f => f.LastWriteTimeUtc) : null);
            foreach (var f in mod) if (f != keep) Delete(f);
        }
        return (n, bytes);

        static string KeyIn(FileInfo f) => Path.GetFileNameWithoutExtension(f.Name);
    }

    // a flat binary form: count, then (archive, entry, length, bytes). No JSON — these hold
    // multi-MB payloads and base64 in a text file would cost more than the compile it is caching.
    static void WriteFile(string path, ModOverrides o)
    {
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs, Encoding.UTF8);
        w.Write(4);                     // format version
        w.Write(o.Items.Count);
        foreach (var (k, v) in o.Items)
        {
            w.Write(k.Archive); w.Write(k.Entry); w.Write(v.Own);
            if (v.IsWholeContent) { w.Write((byte)0); w.Write(v.Bytes!.Length); w.Write(v.Bytes!); }
            else if (v.Chunks is { Length: > 0 } chunks)
            {
                w.Write((byte)2); w.Write(chunks.Length);
                foreach (var c in chunks) { w.Write(c.Chunk); w.Write(c.Data.Length); w.Write(c.Data); }
            }
            else
            {
                w.Write((byte)1); w.Write(v.Edits?.Length ?? 0);
                foreach (var e in v.Edits ?? []) { w.Write(e.Offset); w.Write(e.In ?? ""); w.Write(e.Data.Length); w.Write(e.Data); }
            }
        }
    }

    static ModOverrides ReadFile(string path, string modId)
    {
        using var fs = File.OpenRead(path);
        using var r = new BinaryReader(fs, Encoding.UTF8);
        int version = r.ReadInt32();
        if (version is not (2 or 3 or 4)) throw new InvalidDataException("cache format");
        int n = r.ReadInt32();
        var items = new Dictionary<OverrideKey, Ovr>(n);
        for (int i = 0; i < n; i++)
        {
            string a = r.ReadString(), e = r.ReadString();
            int own = version >= 4 ? r.ReadInt32() : 0;
            byte kind = r.ReadByte();
            if (kind == 0) { int len = r.ReadInt32(); items[new OverrideKey(a, e)] = new Ovr(r.ReadBytes(len), modId) { Own = own }; }
            else if (kind == 2)
            {
                var ch = new ChunkEdit[r.ReadInt32()];
                for (int j = 0; j < ch.Length; j++) { int c = r.ReadInt32(); int l = r.ReadInt32(); ch[j] = new ChunkEdit(c, r.ReadBytes(l)); }
                items[new OverrideKey(a, e)] = new Ovr(ch, modId) { Own = own };
            }
            else
            {
                int ne = r.ReadInt32();
                var ed = new Edit[ne];
                for (int j = 0; j < ne; j++) { int off = r.ReadInt32(); var at = version >= 4 ? r.ReadString() : ""; int l = r.ReadInt32(); ed[j] = new Edit(off, r.ReadBytes(l), at.Length > 0 ? at : null); }
                items[new OverrideKey(a, e)] = new Ovr(ed, modId) { Own = own };
            }
        }
        return new ModOverrides { ModId = modId, Items = items };
    }
}
