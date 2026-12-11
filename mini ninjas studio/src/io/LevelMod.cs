using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// A custom level shipped in a mod AS ITS SOURCE: the level as the studio keeps it plus the few
/// library records the build reads (the "bake kit"). The launcher builds it from the player's own
/// game when the mod is played; the studio's Bake builds it beforehand and ships the result too.
/// </summary>
/// <remarks>
/// (the author 2026-12-06: "can we make exported mod levels keep the modstudio file then have the mod
/// launcher bake them when trying too play. mod studio can have a bake button so it stays
/// prebaked".)
/// <para>The SAME code builds the level in both apps (this file and everything under io/ is compiled
/// into the launcher too), from the same template (<see cref="LevelTemplate"/>, made from the
/// player's own C02), so a level baked by the launcher is the level Build &amp; Play showed.</para>
/// <para>In the mod: <c>level_src/&lt;stem&gt;/level.json</c> and <c>level_src/&lt;stem&gt;/assets/…</c>
/// (asset.json records -- the meshes themselves are read from the game), optionally the prebaked
/// <c>levels/&lt;CODE&gt;/&lt;stem&gt;.zip</c>, and a <c>changes.levels</c> record naming them.</para>
/// </remarks>
public static class LevelMod
{
    /// <summary>Bumped when the kit's layout changes.</summary>
    public const int Version = 1;

    /// <summary>
    /// ⚠ BUMP when the level builder (LevelBuild and its passes) changes what it writes. With
    /// <see cref="LevelTemplate.RecipeVersion"/> (bump when the TEMPLATE changes -- e.g. the unused C02
    /// content stripped out) it is stamped on every level a mod ships ("made_with"): a prebaked
    /// level made before a bump is reported by the launcher as needing a rebake
    /// (<see cref="Outdated"/>), the studio's own bakes go stale (both are in <see cref="Hash"/>), and
    /// the launcher's cached builds are redone (<see cref="Stamp"/> is in its cache key).
    /// </summary>
    /// 2 (2026-12-07): tents -- splinter effect, loot popped above a solid destroyed canvas, never a
    /// one-break tent on a barrel's group (Breakables.Apply).
    /// 3 (2026-12-07): tents -- no PropEffect (the barrel one carried the barrel's SOUND), a second
    /// group carries the destroyed stage when the tent's own has no third child, loot only there.
    /// 4 (2026-12-07): no breakable limit -- past the template's 17 groups new ones are CREATED (GmsEdit).
    /// 5 (2026-12-07): tents on the built ground; their collapsed/destroyed stages solid (no 0x8, a mesh stage's declaration).
    /// 6 (2026-12-07): ⚠ the GMS +0x18 records written the engine's way (CListUser: {0, 1} at pool+4+4·used,
    ///    runtime area shrunk to match) -- 5's crashed the load (int3 0x45c11b) as soon as a tent made one.
    /// 7 (2026-12-08): tents throw the GAME's break effect -- C06's four emitters (wood splinters, shards,
    ///    dust) made for each, switched on by both breaks; a tent's footprint turned the way the game turns it.
    /// 8 (2026-12-08): NOTHING ADDED to a level's scene -- 7's appended emitters moved every geom's pool
    ///    slot and the room trees' handles hit a camera (oki: int3 0x4c7056). The emitters and the extra
    ///    breakables are made of C02's switched-off world instead (GmsEdit, Breakables.Spares).
    /// 9 (2026-12-08): a tent's destroyed stage found among the level's OWN entities too (Breakables.Pairs) --
    ///    a mod's level has no catalogue, so the launcher's bakes (EPIC2) gave every tent one break only.
    /// 10 (2026-12-08): a placed breakable's hitbox is the one it ships with (PlaceAsset.AppendAsset) -- the
    ///    tent's canvas and poles take the hits, its hidden hull only blocks the player. Arrows stick in the
    ///    canvas (Fabric) and a hit no longer plays Default's (tree bark's) impact.
    /// 11 (2026-12-08): a placed breakable's triangles exactly as shipped -- no reversed copies of one-sided
    ///    sheets (the flag tent's copied flag fought its backing patch: "texture flickering").
    /// 12 (2026-12-08): the destroyed tent's canvas collides from BOTH sides (a collision-only reversed twin,
    ///    PlaceAsset.AppendAsset catchLoot) -- the coins dropped through it ("falling below the tent").
    /// 13 (2026-12-08): ...which they still did ("still falls frouh"): dropped loot tests the STATIC world
    ///    only (ZPopItem's line test never runs the dynamic pass) and a tent's stages ride a vase's dynamic
    ///    group. The destroyed canvas now also has a collision-only FLOOR on a static entity of the
    ///    terrain's group, its static-tree entry moved there, switched on with the stage (Breakables.Floor);
    ///    12's twins on the drawn stage are gone. In a prop-heavy level (EPIC2) the hosts left are the
    ///    switched-off sharers of prims props took over in place, found by those prims' bounds from
    ///    before (LevelFile.HijackedBoxes).
    public const int Builder = 13;

    /// <summary>Everything that changes a built level, as one number (the launcher's compile cache key).</summary>
    public static int Stamp => LevelTemplate.RecipeVersion * 10000 + Builder * 100 + Version;

    /// <summary>Where a mod's level sources live in the zip.</summary>
    public const string SrcRoot = "level_src/";

    /// <summary>The sound bank every built level uses (the template's: C02's).</summary>
    public const string AudioFrom = LevelTemplate.FromCode + "/" + LevelTemplate.FromStem;

    static readonly Regex CodeOk = new("^[A-Z0-9]{3}$");
    static readonly Regex Shipped = new("^C\\d\\d$", RegexOptions.IgnoreCase);

    /// <summary>A folder code a mod's level can have: three letters/digits, never a shipped chapter's.</summary>
    public static bool ValidCode(string code) => CodeOk.IsMatch(code) && !Shipped.IsMatch(code);

    /// <summary>
    /// A level's folder code in a mod: "M" and two characters from its name, so the same level keeps
    /// its code between exports (a prebaked copy is built under it) and two mods' levels rarely meet.
    /// </summary>
    public static string CodeFor(string stem, ICollection<string> taken)
    {
        const string b36 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(stem.ToLowerInvariant()));
        int start = (h[0] << 8 | h[1]) % (36 * 36);
        for (int i = 0; i < 36 * 36; i++)
        {
            int n = (start + i) % (36 * 36);
            var c = "M" + b36[n / 36] + b36[n % 36];
            if (!taken.Contains(c)) return c;
        }
        throw new InvalidOperationException("no free level code left");
    }

    // ── the kit ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// What building <paramref name="level"/> reads, as kit entries: <c>level.json</c> (the level, its
    /// props' placement already worked out -- "bw"/"bs") and <c>assets/…</c> (the asset records of
    /// every prop, breakable and enemy body it uses, the catalogue rows of their destroyed stages,
    /// the grass catalogue).
    /// </summary>
    public static SortedDictionary<string, byte[]> Kit(JsonObject level, string assetsDir)
    {
        var kit = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var lv = new JsonObject();
        foreach (var k in new[] { "format", "name", "terrain", "spawn", "zones" })
            if (level[k] is { } v) lv[k] = v.DeepClone();
        var items = new JsonArray();
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var x in level["items"] as JsonArray ?? [])
        {
            if (x is not JsonObject o) continue;
            var c = (JsonObject)o.DeepClone();
            c.Remove("py");                  // the Python studio's own copy: the .mnstudio keeps it
            items.Add(c);
            if (c["entity"]?.ToString() is { Length: > 0 } id) ids.Add(id);
        }
        lv["items"] = items;
        kit["level.json"] = Encoding.UTF8.GetBytes(lv.ToJsonString());

        // a breakable's other halves: its remains, and its destroyed stage (a library prop or a catalogue row)
        var catRows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in Breakables.Pairs(assetsDir))
        {
            if (!ids.Contains(p.WholeAsset)) continue;
            ids.Add(p.RemainsAsset);
            if (p.DestroyedAsset is { } d)
            {
                if (File.Exists(Path.Combine(assetsDir, "entities", d, "asset.json"))) ids.Add(d);
                else catRows.Add(d);
            }
        }
        foreach (var id in ids)
        {
            if (id.Any(ch => !char.IsLetterOrDigit(ch))) continue;
            var aj = Path.Combine(assetsDir, "entities", id, "asset.json");
            if (File.Exists(aj)) kit[$"assets/entities/{id}/asset.json"] = File.ReadAllBytes(aj);
        }
        if (catRows.Count > 0 && File.Exists(Path.Combine(assetsDir, "catalogue.json"))
            && JsonNode.Parse(File.ReadAllBytes(Path.Combine(assetsDir, "catalogue.json"))) is JsonObject cat)
        {
            var rows = new JsonArray();
            foreach (var e in cat["entries"] as JsonArray ?? [])
                if (e is JsonObject eo && catRows.Contains(eo["id"]?.ToString() ?? "")) rows.Add(eo.DeepClone());
            kit["assets/catalogue.json"] = Encoding.UTF8.GetBytes(new JsonObject { ["entries"] = rows }.ToJsonString());
        }
        var grass = Path.Combine(assetsDir, "ground_palette", "grass_catalogue.json");
        if (File.Exists(grass) && (lv["terrain"]?["grass"] as JsonArray)?.Count > 0)
            kit["assets/ground_palette/grass_catalogue.json"] = File.ReadAllBytes(grass);
        return kit;
    }

    /// <summary>The kit's fingerprint: a prebaked level is current while its source's hash is unchanged.</summary>
    public static string Hash(IReadOnlyDictionary<string, byte[]> kit)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(Encoding.UTF8.GetBytes($"kit v{Version} template v{LevelTemplate.RecipeVersion} builder v{Builder}\n"));
        foreach (var (n, b) in kit.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            h.AppendData(Encoding.UTF8.GetBytes($"{n}\n{b.Length}\n"));
            h.AppendData(b);
        }
        return Convert.ToHexString(h.GetHashAndReset(), 0, 12).ToLowerInvariant();
    }

    // ── baking ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Build the level a kit describes into <paramref name="outZip"/>, from the player's own game
    /// (<paramref name="gameDir"/>: the template made from its C02, the props read from its levels).
    /// <paramref name="templateDir"/> keeps the template between bakes. Returns the build log.
    /// </summary>
    public static List<string> Bake(IReadOnlyDictionary<string, byte[]> kit, string gameDir, string templateDir,
                                    string code, string stem, string outZip, Action<string>? progress = null)
    {
        if (!ValidCode(code)) throw new InvalidOperationException($"'{code}' is not a level code a mod can use");
        if (LevelBuild.FileName(stem) != stem) throw new InvalidOperationException($"'{stem}' is not a level file name");
        if (!kit.TryGetValue("level.json", out var lj) || JsonNode.Parse(lj) is not JsonObject level)
            throw new InvalidOperationException("the level's source has no level.json");
        var baseZip = LevelTemplate.Ensure(templateDir, gameDir, progress);
        var work = Path.Combine(Path.GetTempPath(), "mn_level_bake_" + Guid.NewGuid().ToString("N")[..10]);
        var root = Path.GetFullPath(work) + Path.DirectorySeparatorChar;
        try
        {
            Directory.CreateDirectory(work);
            foreach (var (n, b) in kit)
            {
                if (!n.StartsWith("assets/", StringComparison.Ordinal)) continue;
                // ⚠ a mod is someone else's file: nothing in it may write outside the scratch folder
                var p = Path.GetFullPath(Path.Combine(work, n["assets/".Length..].Replace('/', Path.DirectorySeparatorChar)));
                if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"the level's source names a file outside itself ({n})");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, b);
            }
            progress?.Invoke($"building the level {stem}");
            var shipped = PlaceAsset.ShippedLevels(gameDir);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outZip))!);
            return LevelBuild.Build(baseZip, outZip, code, stem, level, LevelBuild.TemplateSpawnIdx(baseZip), work, shipped);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    /// <summary>The kit of one level, read back out of a mod's entries (<c>level_src/&lt;stem&gt;/…</c>).</summary>
    public static SortedDictionary<string, byte[]> KitFrom(IEnumerable<string> entries, Func<string, byte[]> read, string source)
    {
        var prefix = source.TrimEnd('/') + "/";
        var kit = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var e in entries)
            if (e.StartsWith(prefix, StringComparison.Ordinal) && !e.EndsWith('/'))
                kit[e[prefix.Length..]] = read(e);
        return kit;
    }

    /// <summary>A changes.levels record for a level shipped as source (and maybe prebaked), stamped with what made it.</summary>
    public static JsonObject Record(string name, string code, string stem, string hash, bool baked, string studioVersion) => new()
    {
        ["name"] = name, ["code"] = code, ["stem"] = stem,
        ["files"] = baked ? new JsonArray($"levels/{code}/{stem}.zip") : new JsonArray(),
        ["audio_from"] = AudioFrom,
        ["source"] = SrcRoot + stem + "/",
        ["source_hash"] = hash,
        ["baked"] = baked,
        ["made_with"] = MadeWith(studioVersion),
    };

    /// <summary>The versions a level was made (and, if prebaked, built) with.</summary>
    public static JsonObject MadeWith(string studioVersion) => new()
    {
        ["studio"] = studioVersion, ["template"] = LevelTemplate.RecipeVersion, ["builder"] = Builder, ["kit"] = Version,
    };

    /// <summary>
    /// Why a mod's PREBAKED level is out of date (made with an older template or builder than this
    /// program has), or null. A level shipped as source is never out of date: it is built here.
    /// </summary>
    public static string? Outdated(System.Text.Json.JsonElement rec)
    {
        try
        {
            if (rec.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            bool prebaked = rec.TryGetProperty("files", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.Array
                            && f.EnumerateArray().Any(x => x.GetString()?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true);
            // a level with no source at all (the Python studio's) cannot be rebaked by anyone: not reported
            if (!prebaked || !rec.TryGetProperty("source", out _)) return null;
            int Int(string k) => rec.TryGetProperty("made_with", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Object
                                 && m.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : 0;
            string nm = rec.TryGetProperty("name", out var n) ? n.GetString() ?? "a level" : "a level";
            if (Int("template") < LevelTemplate.RecipeVersion) return $"{nm} was baked on an older level template (v{Int("template")}, now v{LevelTemplate.RecipeVersion})";
            if (Int("builder") < Builder) return $"{nm} was baked by an older level builder (v{Int("builder")}, now v{Builder})";
            return null;
        }
        catch { return null; }
    }

}
