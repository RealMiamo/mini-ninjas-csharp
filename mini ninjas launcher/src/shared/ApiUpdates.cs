using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Launcher;

/// <summary>
/// Mod updates (the author 2026-12-22: "can we also add a way too check if the mod has an update? How would we do this? frouh the
/// file name? and or name of mod?"): which installed mods and packs have a newer file on GameBanana, and one click to get it.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ BY WHERE IT CAME FROM, NOT BY ITS NAME. A mod installed from Browse is linked to its submission
/// (gamebanana_links.json), which now also keeps the FILE it was (<c>file_id</c>, <c>file_date</c>): a newer file on the
/// submission is an update, exactly. Links from before that have no file: the newest file counts as an update only when
/// GameBanana got it after the mod arrived here, and the answer is remembered from then on.
/// </para>
/// <para>
/// A mod nobody linked (put in mods/ by hand) is found by its bytes: GameBanana gives every file's MD5, so a zip that is
/// one of them byte for byte is linked without asking, and knows which file it is. A pack unpacked here keeps its zip's MD5
/// in pack.json for the same reason. Only a match by NAME is a guess: that one is asked about, once ("Is this the one?").
/// </para>
/// <para>
/// ⚠ AN UPDATE KEEPS WHAT IS ON AND WORN. A mod's new file goes in under its old name, so its id does not change; a pack's
/// new version replaces the pack's folder, and any mod of it that moved inside is followed by its file name
/// (<see cref="Skins.SkinInventory.Rekey"/>). What is replaced goes to the Recycle Bin.
/// </para>
/// </remarks>
public sealed partial class Api
{
    /// <summary>One file of a GameBanana submission.</summary>
    sealed record GbFile(long Id, string File, long Date, long Size, string Md5, string Url);

    /// <summary>What was found the last time: kept in cache/mod_updates.json, read by the Mods tab.</summary>
    static string UpdatesPath => Path.Combine(AppDir, "cache", "mod_updates.json");

    /// <summary>"That is not the one": local id -> GameBanana ids it is not. User data, beside gamebanana_links.json.</summary>
    static string NotThesePath => Path.Combine(AppDir, "gamebanana_not_these.json");

    static readonly TimeSpan UpdatesEvery = TimeSpan.FromHours(6);

    // ── what GameBanana has ─────────────────────────────────────────────────────────────────

    /// <summary>A submission's page: its name, who made it, and its files (zips and texture packs).</summary>
    static async Task<(JsonObject Page, List<GbFile> Files)?> GbProfile(int gbId)
    {
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{GameBananaApi}/Mod/{gbId}/ProfilePage");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            if (JsonNode.Parse(await resp.Content.ReadAsStringAsync()) is not JsonObject page) return null;
            var files = new List<GbFile>();
            IEnumerable<JsonNode?> raw = page["_aFiles"] switch
            {
                JsonArray a => a,
                JsonObject o => o.Select(kv => kv.Value),       // the API also gives them keyed by file id
                _ => [],
            };
            foreach (var f in raw.OfType<JsonObject>())
            {
                var name = S(f, "_sFile");
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase)) continue;
                files.Add(new(L(f, "_idRow"), name, L(f, "_tsDateAdded"), L(f, "_nFilesize"), S(f, "_sMd5Checksum").ToLowerInvariant(), S(f, "_sDownloadUrl")));
            }
            return (page, files);
        }
        catch { return null; }
    }

    static string S(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static long L(JsonObject o, string k) => o[k] is JsonValue v ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<string>(out var s) && long.TryParse(s, out var p) ? p : 0 : 0;

    /// <summary>Every Mini Ninjas mod on GameBanana (the Subfeed, page by page): id and name.</summary>
    static async Task<List<(int Id, string Name)>> GbAllMods()
    {
        var all = new List<(int, string)>();
        for (int page = 1; page <= 20; page++)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{GameBananaApi}/Game/{GameBananaGameId}/Subfeed?_nPage={page}");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            if (JsonNode.Parse(await resp.Content.ReadAsStringAsync()) is not JsonObject feed) break;
            var recs = feed["_aRecords"] as JsonArray ?? [];
            foreach (var r in recs.OfType<JsonObject>())
                if (S(r, "_sModelName") == "Mod") all.Add(((int)L(r, "_idRow"), S(r, "_sName")));
            if (recs.Count == 0 || feed["_aMetadata"]?["_bIsComplete"] is JsonValue c && c.TryGetValue<bool>(out var done) && done) break;
        }
        return all;
    }

    /// <summary>The file a submission would be updated to: its newest zip or texture pack.</summary>
    static GbFile? Newest(List<GbFile> files) => files.OrderByDescending(f => f.Date).ThenByDescending(f => f.Id).FirstOrDefault();

    // ── what is here ────────────────────────────────────────────────────────────────────────

    /// <summary>One thing here that can have an update: a loose mod, or a pack (its id is "Folder/").</summary>
    sealed record Local(string Id, string Path, bool Pack, string Name, string FileName, string Md5, long Size, DateTime Arrived);

    /// <summary>The loose mods and the packs (a pack's own mods update with the pack, never one by one).</summary>
    static List<Local> Locals()
    {
        var outp = new List<Local>();
        if (!Directory.Exists(ModsDir)) return outp;
        foreach (var p in ModFiles().Where(p => ModPacks.PackOf(ModId(p)).Length == 0))
        {
            var fi = new FileInfo(p);
            string name = Path.GetFileNameWithoutExtension(p);
            if (!IsTpf(p))
                try { using var m = MiniNinjas.Mods.ModPackage.Open(p); if (m.Manifest?.name is { Length: > 0 } n) name = n; } catch { }
            outp.Add(new(ModId(p), p, false, name, fi.Name, Md5Of(p), fi.Length, fi.LastWriteTimeUtc));
        }
        foreach (var dir in ModPacks.Folders(ModsDir))
        {
            if (ModPacks.ModsIn(dir).Count == 0) continue;
            var info = ModPacks.Read(dir);
            JsonObject? pj = null;
            try { pj = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, ModPacks.PackJson))) as JsonObject; } catch { }
            var arrived = pj?["unpacked"]?.ToString() is { } u && DateTime.TryParse(u, out var t) ? t.ToUniversalTime() : Directory.GetCreationTimeUtc(dir);
            outp.Add(new(info.Folder + "/", dir, true, info.Name, pj?["unpacked_from"]?.ToString() ?? "",
                         (pj?["source_md5"]?.ToString() ?? "").ToLowerInvariant(), 0, arrived));
        }
        return outp;
    }

    /// <summary>A file's MD5, cached by path, size and write time (every mod is asked on every check).</summary>
    static string Md5Of(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            var key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            lock (_md5)
            {
                if (_md5.TryGetValue(key, out var hit)) return hit;
                using var f = File.OpenRead(path);
                return _md5[key] = Convert.ToHexString(MD5.HashData(f)).ToLowerInvariant();
            }
        }
        catch { return ""; }
    }

    static readonly Dictionary<string, string> _md5 = [];

    /// <summary>"Hiro Gray Camo", "hiro_gray_camo_mod" -> "hirograycamo": what two names are compared by.</summary>
    static string Plain(string name)
    {
        var s = new string([.. name.ToLowerInvariant().Where(char.IsLetterOrDigit)]);
        foreach (var tail in new[] { "mod", "zip" }) if (s.EndsWith(tail) && s.Length > tail.Length + 3) s = s[..^tail.Length];
        return s;
    }

    static Dictionary<string, HashSet<int>> LoadNotThese()
    {
        try
        {
            var o = File.Exists(NotThesePath) ? JsonNode.Parse(File.ReadAllText(NotThesePath)) as JsonObject : null;
            return o?.ToDictionary(kv => kv.Key, kv => (kv.Value as JsonArray ?? []).Select(x => (int)(x?.GetValue<long>() ?? 0)).ToHashSet(), StringComparer.OrdinalIgnoreCase)
                   ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    // ── the check ───────────────────────────────────────────────────────────────────────────

    static readonly SemaphoreSlim _checking = new(1, 1);

    /// <summary>
    /// Which mods and packs have a newer file on GameBanana. At most every 6 hours unless asked (<paramref name="force"/>);
    /// the Mods tab reads the answer from cache/mod_updates.json.
    /// </summary>
    public async Task<object> check_mod_updates(bool force = false)
    {
        try
        {
            if (!force && ReadUpdates()["checked"]?.ToString() is { } was && DateTime.TryParse(was, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                && DateTime.UtcNow - at.ToUniversalTime() < UpdatesEvery)
                return new { ok = true, cached = true, updates = ReadUpdates()["updates"]?.AsObject().Count ?? 0, linked = Array.Empty<string>(), suggestions = ReadUpdates()["suggestions"]?.AsObject().Count ?? 0 };
            if (!await _checking.WaitAsync(0)) return new { ok = true, busy = true };
            try { return await Task.Run(CheckNow); }
            finally { _checking.Release(); }
        }
        catch (Exception e) { return new { ok = false, error = "GameBanana could not be reached: " + e.Message }; }
    }

    async Task<object> CheckNow()
    {
        var links = LoadGbLinks();
        var locals = Locals();
        var notThese = LoadNotThese();

        // every Mini Ninjas submission, and every one something here is linked to (one may have left the feed)
        var feed = await GbAllMods();
        var ids = feed.Select(f => f.Id).Concat(links.Values.Select(l => l.id)).Where(i => i > 0).Distinct().ToList();
        var pages = new Dictionary<int, (JsonObject Page, List<GbFile> Files)>();
        using (var gate = new SemaphoreSlim(4))
            await Task.WhenAll(ids.Select(async id =>
            {
                await gate.WaitAsync();
                try { if (await GbProfile(id) is { } p) lock (pages) pages[id] = p; }
                finally { gate.Release(); }
            }));
        var byMd5 = new Dictionary<string, (int GbId, GbFile File)>();
        foreach (var (id, p) in pages) foreach (var f in p.Files) if (f.Md5.Length > 0) byMd5.TryAdd(f.Md5, (id, f));

        var updates = new JsonObject();
        var suggestions = new JsonObject();
        var linked = new List<string>();
        bool linksChanged = false;
        var taken = links.Where(kv => locals.Any(l => l.Id.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))).Select(kv => kv.Value.id).ToHashSet();

        foreach (var here in locals)
        {
            var link = links.GetValueOrDefault(here.Id);
            GbFile? have = null;

            // ── not linked: by its bytes (certain), by its file's name and size (as good), else by its name (asked) ──
            if (link is null)
            {
                (int GbId, GbFile File)? found = here.Md5.Length > 0 && byMd5.TryGetValue(here.Md5, out var m) ? m : null;
                found ??= pages.SelectMany(p => p.Value.Files.Select(f => (p.Key, f)))
                               .Where(x => x.f.File.Equals(here.FileName, StringComparison.OrdinalIgnoreCase) && here.FileName.Length >= 8
                                           && (here.Pack || x.f.Size == here.Size))
                               .Select(x => ((int, GbFile)?)x).FirstOrDefault();
                if (found is { } hit && pages.TryGetValue(hit.GbId, out var pg))
                {
                    links[here.Id] = link = LinkFrom(hit.GbId, pg.Page, hit.File);
                    linksChanged = true;
                    taken.Add(hit.GbId);
                    linked.Add(here.Name);
                    have = hit.File;
                }
                else
                {
                    var plain = Plain(here.Name);
                    var guess = feed.FirstOrDefault(f => !taken.Contains(f.Id) && plain.Length >= 4
                                                         && (Plain(f.Name) == plain || Plain(f.Name) == Plain(Path.GetFileNameWithoutExtension(here.FileName))));
                    if (guess.Id > 0 && !(notThese.GetValueOrDefault(here.Id)?.Contains(guess.Id) ?? false) && pages.TryGetValue(guess.Id, out var gp))
                        suggestions[here.Id] = new JsonObject
                        {
                            ["gb_id"] = guess.Id, ["name"] = guess.Name,
                            ["author"] = gp.Page["_aSubmitter"]?["_sName"]?.ToString() ?? "",
                            ["profile_url"] = S(gp.Page, "_sProfileUrl"),
                        };
                    continue;
                }
            }

            if (!pages.TryGetValue(link.id, out var page) || Newest(page.Files) is not { } newest) continue;
            // which file it is: as recorded, else by its bytes, else (an old link) the newest if it arrived after that
            have ??= link.file_id > 0 ? page.Files.FirstOrDefault(f => f.Id == link.file_id) ?? new GbFile(link.file_id, "", link.file_date, 0, "", "") : null;
            have ??= page.Files.FirstOrDefault(f => f.Md5.Length > 0 && f.Md5 == here.Md5);
            if (have is null && here.Arrived >= DateTimeOffset.FromUnixTimeSeconds(newest.Date).UtcDateTime) have = newest;
            if (have is not null && (link.file_id != have.Id || link.file_date != have.Date))
            {
                link.file_id = have.Id; link.file_date = have.Date;
                linksChanged = true;
            }
            bool newer = have is null || (newest.Id != have.Id && newest.Date > have.Date);
            if (!newer) continue;
            updates[here.Id] = new JsonObject
            {
                ["gb_id"] = link.id, ["name"] = here.Name, ["file_id"] = newest.Id, ["file"] = newest.File,
                ["date"] = newest.Date, ["size"] = newest.Size, ["version"] = S(page.Page, "_sVersion"),
            };
        }

        if (linksChanged) { SaveGbLinks(links); _gbLinks = links; }
        var doc = new JsonObject { ["checked"] = DateTime.UtcNow.ToString("o"), ["updates"] = updates, ["suggestions"] = suggestions };
        Directory.CreateDirectory(Path.GetDirectoryName(UpdatesPath)!);
        File.WriteAllText(UpdatesPath, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return new { ok = true, cached = false, updates = updates.Count, names = updates.Select(u => u.Value?["name"]?.ToString() ?? u.Key).ToArray(), linked, suggestions = suggestions.Count, checkedMods = locals.Count };
    }

    /// <summary>A link to a submission, as gamebanana_install writes one.</summary>
    static GbLink LinkFrom(int gbId, JsonObject page, GbFile? file) => new()
    {
        id = gbId,
        profile_url = S(page, "_sProfileUrl"),
        name = S(page, "_sName"),
        author = page["_aSubmitter"]?["_sName"]?.ToString() ?? "",
        submitter_url = page["_aSubmitter"]?["_sProfileUrl"]?.ToString() ?? "",
        file_id = file?.Id ?? 0,
        file_date = file?.Date ?? 0,
    };

    static JsonObject ReadUpdates()
    {
        try { return File.Exists(UpdatesPath) && JsonNode.Parse(File.ReadAllText(UpdatesPath)) is JsonObject o ? o : new(); }
        catch { return new(); }
    }

    static void ForgetUpdate(string id, string section = "updates")
    {
        var doc = ReadUpdates();
        if (doc[section] is JsonObject s && s.Remove(id))
            try { File.WriteAllText(UpdatesPath, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    /// <summary>What the Mods tab shows of the last check, for one mod or pack: its update, and a guess to ask about.</summary>
    static (JsonObject? Update, JsonObject? Suggest) UpdateOf(JsonObject doc, string id) =>
        (doc["updates"]?[id] as JsonObject, doc["suggestions"]?[id] as JsonObject);

    /// <summary>The update's line in the Mods tab: "update: Dec 22, 171 MB".</summary>
    static string UpdateText(JsonObject? u)
    {
        if (u is null) return "";
        var when = DateTimeOffset.FromUnixTimeSeconds(u["date"]?.GetValue<long>() ?? 0).LocalDateTime;
        var mb = (u["size"]?.GetValue<long>() ?? 0) / 1048576.0;
        var ver = u["version"]?.ToString() is { Length: > 0 } v ? "v" + v + ", " : "";
        var day = when.ToString(when.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
        return ver + day + (mb > 0 ? ", " + (mb < 1 ? "<1" : mb.ToString("n0", System.Globalization.CultureInfo.InvariantCulture)) + " MB" : "");
    }

    // ── "Is this the one?" ──────────────────────────────────────────────────────────────────

    /// <summary>The answer to a guess by name: yes links it (its updates are checked from then on), no is never asked again.</summary>
    public async Task<object> answer_gb_guess(string? id, string? gbId, bool yes)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id) || !int.TryParse(gbId, out var gb) || gb <= 0) return new { ok = false, error = "no mod" };
            ForgetUpdate(id, "suggestions");
            if (!yes)
            {
                var not = LoadNotThese();
                if (!not.TryGetValue(id, out var set)) not[id] = set = [];
                set.Add(gb);
                File.WriteAllText(NotThesePath, new JsonObject(not.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)new JsonArray([.. kv.Value.Select(x => (JsonNode)x)]))))
                    .ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return new { ok = true };
            }
            if (await GbProfile(gb) is not { } p) return new { ok = false, error = "GameBanana could not be reached" };
            var links = LoadGbLinks();
            links[id] = LinkFrom(gb, p.Page, null);
            SaveGbLinks(links);
            _gbLinks = links;
            // and is there a newer file than the one here? asked now, not in 6 hours
            await CheckNow();
            return new { ok = true, update = ReadUpdates()["updates"]?[id] is not null };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
    }

    // ── updating ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A mod or pack to its newest file on GameBanana, keeping what is on and worn of it. What it replaces goes to the
    /// Recycle Bin.
    /// </summary>
    public async Task<object> update_mod(string? id)
    {
        id = (id ?? "").Trim();
        var links = LoadGbLinks();
        if (id.Length == 0 || !links.TryGetValue(id, out var link) || link.id <= 0) return new { ok = false, error = "it is not known where this mod came from" };
        if (ModPath(id) is not { } here || !(File.Exists(here) || Directory.Exists(here))) return new { ok = false, error = "that mod is not there any more" };
        if (await GbProfile(link.id) is not { } page || Newest(page.Files) is not { } newest) return new { ok = false, error = "GameBanana has no file for it" };
        bool pack = Directory.Exists(here);
        var name = pack ? ModPacks.Read(here).Name : Path.GetFileNameWithoutExtension(here);

        var downloads = Path.Combine(AppDir, "cache", "downloads");
        Directory.CreateDirectory(downloads);
        var tmp = Path.Combine(downloads, $"gb{link.id}-{Guid.NewGuid().ToString("N")[..8]}{(newest.File.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase) ? ".tpf" : ".zip")}");
        try
        {
            try { await DownloadTo(newest.Url, tmp, name); }
            catch (OperationCanceledException) { return new { ok = false, error = "download failed: GameBanana stopped sending it for 30 seconds" }; }
            catch (Exception e) { return new { ok = false, error = "download failed: " + e.Message }; }
            Host?.Status($"Putting in the new {name}…");
            var shot = (await FetchGbThumb(link.id)).Shot;
            var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string newId = id;

            if (pack || ModPacks.Waits(tmp))
            {
                // the new version, unpacked beside the old one; then the old one out and the new one in its place
                var folder = pack ? Path.GetFileName(here) : null;
                JsonObject? pj = null;
                if (pack) try { pj = JsonNode.Parse(File.ReadAllText(Path.Combine(here, ModPacks.PackJson))) as JsonObject; } catch { }
                var about = new JsonObject
                {
                    ["name"] = pj?["name"]?.ToString() is { Length: > 0 } pn ? pn : link.name.Length > 0 ? link.name : name,
                    ["author"] = link.author,
                    ["unpacked_from"] = newest.File,
                    ["source_md5"] = newest.Md5,
                    ["gamebanana"] = new JsonObject
                    {
                        ["id"] = link.id, ["file_id"] = newest.Id, ["file"] = newest.File, ["file_date"] = newest.Date,
                        ["profile_url"] = link.profile_url, ["submitter_url"] = link.submitter_url,
                    },
                };
                var made = await Task.Run(() => ModPacks.Unpack(tmp, ModsDir, folder ?? (link.name.Length > 0 ? link.name : name), about, s => Host?.Status(s)));
                if (!made.Pack) throw new InvalidDataException("the new version is one mod, not a pack");
                var fresh = Path.Combine(ModsDir, made.Id.TrimEnd('/'));
                var oldIds = pack ? ModPacks.ModsIn(here).Select(ModId).ToList() : [id];
                if (pack)
                {
                    if (!ModPacks.Recycle(here)) Directory.Delete(here, true);
                    Directory.Move(fresh, here);
                    fresh = here;
                    newId = id;
                }
                else
                {
                    if (!ModPacks.Recycle(here)) File.Delete(here);
                    newId = made.Id;
                }
                if (shot is { } ps) try { File.WriteAllBytes(Path.Combine(fresh, GbThumbPrefix + ps.Ext), ps.Raw); } catch { }
                // a mod of it that is not where it was: followed by its file name
                var now = ModPacks.ModsIn(fresh).Select(ModId).ToList();
                foreach (var old in oldIds.Where(o => !now.Contains(o, StringComparer.OrdinalIgnoreCase)))
                    if (now.FirstOrDefault(n => Path.GetFileName(n).Equals(Path.GetFileName(old), StringComparison.OrdinalIgnoreCase)) is { } to)
                        moved[old] = to;
            }
            else
            {
                // ⚠ UNDER ITS OLD NAME, whatever GameBanana calls the new file: the id stays, and with it what is on and worn
                // (only a texture pack that became a zip, or the other way round, takes the new kind's ending)
                var to = Path.ChangeExtension(here, Path.GetExtension(tmp));
                if (!ModPacks.Recycle(here)) File.Delete(here);
                File.Move(tmp, to, overwrite: true);
                if (!to.Equals(here, StringComparison.OrdinalIgnoreCase)) moved[id] = newId = ModId(to);
                if (to.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && shot is { } one) PutThumb(to, one);
            }

            // what is on and worn follows anything that moved
            if (moved.Count > 0)
            {
                var cfg = LoadConfig();
                if (cfg["enabled_mods"] is JsonArray on)
                    cfg["enabled_mods"] = new JsonArray([.. on.Select(x => (JsonNode)(moved.GetValueOrDefault(x?.ToString() ?? "") ?? x?.ToString() ?? ""))]);
                SaveConfig(cfg);
                try { Wardrobe.Rekey(moved); } catch { }
            }
            links = LoadGbLinks();
            links.Remove(id);
            link.file_id = newest.Id; link.file_date = newest.Date;
            links[newId] = link;
            SaveGbLinks(links);
            _gbLinks = links;
            ForgetUpdate(id);
            return new { ok = true, name, id = newId, pack = newId.EndsWith('/') };
        }
        catch (Exception e) { return new { ok = false, error = e.Message }; }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }
}
