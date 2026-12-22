using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Launcher;

/// <summary>
/// Mod packs: one download with many mods in it (the author 2026-12-22: "if a mod zip has multiple mods in it could we make that
/// work? so someone can have multiple mods into 1 then on the mod itself we can have a button too show all mods under the
/// mod", and "i dont want the new feature too be spesificly for this mod but as a modpack feature").
/// </summary>
/// <remarks>
/// <para>
/// A PACK ON DISK IS A FOLDER IN mods/ — <c>mods/Weapons Pack/</c> — holding its mods (zips and texture packs, at any
/// depth) and whatever else it came with (a readme, pictures), plus <c>pack.json</c> saying what it is and where it came
/// from. Every mod in it is an ordinary mod. Its id is its path inside mods/ ("Weapons Pack/mods/Bow.zip"), and that id is
/// what enabled_mods, skins.db and the code-mod yes are keyed by. A mod of its own keeps its bare file name, so nothing
/// installed before packs changes its id.
/// </para>
/// <para>
/// A PACK ZIP (no mod.json of its own, two or more mods inside) is never a mod. Dropped into mods/, it is unpacked into a
/// folder and the zip goes to the Recycle Bin. Downloaded from Browse, it is unpacked straight from the download. A zip
/// that only wraps ONE mod (GameBanana's "MyMod.zip" holding "MyMod/MyMod.zip") is unwrapped to that mod, which is the
/// same problem in small: before this, such a zip sat in the list as a mod with nothing in it.
/// </para>
/// <para>
/// ⚠ A ZIP WRAPPING ONE TEXTURE PACK (.tpf) IS LEFT ALONE: <see cref="Api.IsTpf"/> already reads those, and Browse's
/// texture mods all come that way.
/// </para>
/// </remarks>
public static class ModPacks
{
    public const string PackJson = "pack.json";

    static bool IsModName(string name) =>
        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase);

    static readonly char Sep = Path.DirectorySeparatorChar;

    // ── ids ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>A mod's id: its path inside mods/, with '/' ("Bow.zip", or "Weapons Pack/mods/Bow.zip" in a pack).</summary>
    public static string IdOf(string modsDir, string path) =>
        Path.GetRelativePath(modsDir, path).Replace(Sep, '/');

    /// <summary>The file (or a pack's folder) an id names, or null when the id would lead out of mods/.</summary>
    /// <remarks>⚠ IDS COME BACK FROM THE INTERFACE AND FROM config.json: one with ".." in it must not reach a file outside mods/.</remarks>
    public static string? PathOf(string modsDir, string? id)
    {
        id = (id ?? "").Replace('\\', '/').Trim().TrimEnd('/');
        if (id.Length == 0 || Path.IsPathRooted(id) || id.Contains(':') || id.Split('/').Any(s => s is "" or "." or "..")) return null;
        var root = Path.GetFullPath(modsDir).TrimEnd(Sep) + Sep;
        var full = Path.GetFullPath(Path.Combine(root, id.Replace('/', Sep)));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>The pack folder a mod id is in, or "" for a mod of its own.</summary>
    public static string PackOf(string id)
    {
        var i = id.IndexOf('/');
        return i > 0 ? id[..i] : "";
    }

    // ── the packs there are ─────────────────────────────────────────────────────────────────

    /// <summary>Every pack: the folders in mods/ (one that starts with '.' is a pack being unpacked).</summary>
    public static List<string> Folders(string modsDir)
    {
        try
        {
            return Directory.Exists(modsDir)
                ? [.. Directory.EnumerateDirectories(modsDir).Where(d => !Path.GetFileName(d).StartsWith('.')).Order(StringComparer.OrdinalIgnoreCase)]
                : [];
        }
        catch { return []; }
    }

    /// <summary>
    /// Every mod in a mods folder: the loose ones (zips that are not packs waiting to be unpacked, and texture packs), in
    /// name order, then each pack's.
    /// </summary>
    public static string[] AllMods(string modsDir) =>
        !Directory.Exists(modsDir)
            ? []
            : [.. Directory.GetFiles(modsDir, "*.zip").Where(p => !Waits(p))
                  .Concat(Directory.GetFiles(modsDir, "*.tpf"))
                  .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                  .Concat(Folders(modsDir).SelectMany(ModsIn))];

    /// <summary>The mods in one pack's folder, at any depth, in name order.</summary>
    public static List<string> ModsIn(string packDir)
    {
        try
        {
            return [.. Directory.EnumerateFiles(packDir, "*", SearchOption.AllDirectories)
                                .Where(f => IsModName(f) && !f.Contains(Sep + ".", StringComparison.Ordinal))
                                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)];
        }
        catch { return []; }
    }

    /// <summary>What a pack says about itself.</summary>
    /// <param name="Picture">Its cover picture, if it has one (in the folder or one folder down).</param>
    public sealed record Info(string Folder, string Name, string Author, string Description, string Version,
                              int GbId, long GbFileId, string ProfileUrl, string AuthorUrl, string? Picture);

    /// <summary>
    /// What a pack is called and who made it: <c>pack.json</c>, else its readme, else the folder's name.
    /// </summary>
    /// <remarks>
    /// The readme is there because a pack someone unzipped by hand has no pack.json, and its folder name is a download's
    /// file name ("minininjas-weapons-and-skins-modpack"). Its readme's first line is the real title.
    /// </remarks>
    public static Info Read(string packDir)
    {
        var folder = Path.GetFileName(packDir.TrimEnd(Sep));
        string name = "", author = "", desc = "", version = "", url = "", authorUrl = "";
        int gb = 0; long file = 0;
        try
        {
            var p = Path.Combine(packDir, PackJson);
            if (File.Exists(p) && JsonNode.Parse(File.ReadAllText(p)) is JsonObject o)
            {
                name = Str(o, "name"); author = Str(o, "author"); desc = Str(o, "description"); version = Str(o, "version");
                if (o["gamebanana"] is JsonObject g)
                {
                    gb = (int)Num(g["id"]); file = Num(g["file_id"]);
                    url = Str(g, "profile_url"); authorUrl = Str(g, "submitter_url");
                }
            }
        }
        catch { }
        if (name.Length == 0 || desc.Length == 0)
        {
            var (rn, rd) = FromReadme(packDir);
            if (name.Length == 0) name = rn;
            if (desc.Length == 0) desc = rd;
        }
        if (name.Length == 0) name = Pretty(folder);
        return new(folder, name, author, desc, version, gb, file, url, authorUrl, PictureOf(packDir));
    }

    static string Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    static long Num(JsonNode? n) =>
        n is JsonValue v ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<string>(out var s) && long.TryParse(s, out var p) ? p : 0 : 0;

    /// <summary>A readme's title (its first line) and description (the first line after it).</summary>
    static (string Name, string Desc) FromReadme(string packDir)
    {
        try
        {
            var readme = Directory.EnumerateFiles(packDir)
                .Where(f => Path.GetFileName(f).StartsWith("readme", StringComparison.OrdinalIgnoreCase)
                            && Path.GetExtension(f).ToLowerInvariant() is ".txt" or ".md" or "")
                .Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (readme is null || new FileInfo(readme).Length > 256 * 1024) return ("", "");
            var lines = File.ReadAllLines(readme).Select(l => l.Trim().TrimStart('#').Trim()).Where(l => l.Length > 0).ToList();
            if (lines.Count == 0) return ("", "");
            var title = lines[0].Length <= 80 ? lines[0] : "";
            // AN ALL-CAPS TITLE READS AS SHOUTING in a list of mods: "MINI NINJAS: WEAPONS & SKINS PACK" -> "Mini Ninjas: Weapons & Skins Pack"
            if (title.Any(char.IsLetter) && title == title.ToUpperInvariant())
                title = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(title.ToLowerInvariant());
            var desc = lines.Skip(1).FirstOrDefault(l => l.Length > 20 && l.Any(char.IsLower)) ?? "";
            return (title, desc);
        }
        catch { return ("", ""); }
    }

    /// <summary>"minininjas-weapons-and-skins-modpack" -> "Minininjas weapons and skins modpack".</summary>
    static string Pretty(string folder)
    {
        var s = folder.Replace('_', ' ').Replace('-', ' ').Trim();
        return s.Length == 0 ? folder : char.ToUpperInvariant(s[0]) + s[1..];
    }

    static readonly string[] PictureExt = [".png", ".jpg", ".jpeg", ".webp", ".gif"];

    /// <summary>The pack's picture: GameBanana's, else one called cover/preview/thumb, else the first, in the folder or one down.</summary>
    static string? PictureOf(string packDir)
    {
        try
        {
            var pics = Directory.EnumerateFiles(packDir)
                .Concat(Directory.EnumerateDirectories(packDir).SelectMany(d => Directory.EnumerateFiles(d)))
                .Where(f => PictureExt.Contains(Path.GetExtension(f).ToLowerInvariant()) && new FileInfo(f).Length < 8 << 20)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            int Rank(string f)
            {
                var n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                return n.StartsWith("gamebanana_thumb") ? 0 : n.Contains("cover") ? 1 : n.Contains("preview") || n.Contains("thumb") ? 2 : 3;
            }
            return pics.OrderBy(Rank).FirstOrDefault();
        }
        catch { return null; }
    }

    // ── a pack zip ──────────────────────────────────────────────────────────────────────────

    static readonly Dictionary<string, List<string>> _inside = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The mods inside a zip — entries that are mods, and folders with a mod.json — or none when the zip is a mod itself.
    /// </summary>
    /// <remarks>
    /// Read from the zip's directory only, and cached by path, size and write time: every zip in mods/ is asked on every
    /// listing. A zip that cannot be read (still being copied in) is no pack.
    /// </remarks>
    public static List<string> Inside(string zipPath)
    {
        try
        {
            if (!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return [];
            var fi = new FileInfo(zipPath);
            if (!fi.Exists) return [];
            var key = $"{zipPath}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            lock (_inside)
                if (_inside.TryGetValue(key, out var hit)) return hit;
            List<string> found;
            using (var z = ZipFile.OpenRead(zipPath)) found = Inside(z);
            lock (_inside) _inside[key] = found;
            return found;
        }
        catch { return []; }
    }

    static List<string> Inside(ZipArchive z)
    {
        var names = z.Entries.Select(e => e.FullName.Replace('\\', '/'))
                             .Where(n => !n.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)).ToList();
        if (names.Any(n => n.Equals("mod.json", StringComparison.OrdinalIgnoreCase))) return [];
        // a mod kept as a folder (unzipped): "Bow/mod.json" is the mod "Bow/"
        var folders = names.Where(n => n.EndsWith("/mod.json", StringComparison.OrdinalIgnoreCase))
                           .Select(n => n[..^"mod.json".Length]).ToList();
        // the outermost only: a level zip INSIDE a folder mod is part of that mod, not a mod of the pack
        folders = [.. folders.Where(f => !folders.Any(o => o != f && f.StartsWith(o, StringComparison.OrdinalIgnoreCase)))];
        var files = names.Where(n => !n.EndsWith('/') && IsModName(n)
                                     && !folders.Any(f => n.StartsWith(f, StringComparison.OrdinalIgnoreCase))).ToList();
        return [.. files, .. folders];
    }

    /// <summary>Is this a zip to unpack: a pack (two mods or more), or a wrapper round one mod that is not a texture pack?</summary>
    public static bool Waits(string zipPath)
    {
        var inside = Inside(zipPath);
        return inside.Count >= 2 || (inside.Count == 1 && !inside[0].EndsWith(".tpf", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What <see cref="Unpack"/> made.</summary>
    /// <param name="Id">The pack's folder followed by '/', or the one mod's id.</param>
    public sealed record Unpacked(string Id, bool Pack, int Mods, string Name);

    /// <summary>
    /// Unpack a pack zip into a folder of its own in mods/, or unwrap a zip round one mod into mods/.
    /// </summary>
    /// <param name="name">What to call it; null = the zip's name.</param>
    /// <param name="about">What goes in pack.json besides what the zip says (name, author, gamebanana...).</param>
    /// <remarks>
    /// <para>
    /// ⚠ UNPACKED INTO A HIDDEN FOLDER FIRST (".unpacking ..."), and moved into place only when every file is out: the mods
    /// list never sees half a pack, and a pack that fails to unpack leaves nothing behind.
    /// </para>
    /// <para>
    /// ⚠ EVERY NAME IS CHECKED TO STAY INSIDE THE FOLDER. A zip from the internet can name "../../ninja.exe".
    /// </para>
    /// </remarks>
    public static Unpacked Unpack(string zipPath, string modsDir, string? name, JsonObject? about, Action<string>? said)
    {
        Directory.CreateDirectory(modsDir);
        using var z = ZipFile.OpenRead(zipPath);
        var inside = Inside(z);
        if (inside.Count == 0) throw new InvalidDataException("there are no mods in it");
        var title = Safe(name ?? Path.GetFileNameWithoutExtension(zipPath));
        if (inside.Count == 1 && !inside[0].EndsWith(".tpf", StringComparison.OrdinalIgnoreCase))
            return Unwrap(z, inside[0], modsDir, said);

        var tmp = Path.Combine(modsDir, ".unpacking " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var root = Path.GetFullPath(tmp).TrimEnd(Sep) + Sep;
            int n = 0, total = z.Entries.Count;
            foreach (var e in z.Entries)
            {
                var rel = e.FullName.Replace('\\', '/');
                if (rel.EndsWith('/') || rel.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue;
                var to = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Sep)));
                if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                e.ExtractToFile(to, overwrite: true);
                if (++n % 20 == 0) said?.Invoke($"Unpacking {title}: {n} of {total} files…");
            }
            // a mod kept as a folder becomes a zip: the only kind of mod the launcher reads
            foreach (var f in inside.Where(i => i.EndsWith('/')))
            {
                var dir = Path.GetFullPath(Path.Combine(root, f.TrimEnd('/').Replace('/', Sep)));
                if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir)) continue;
                ZipFile.CreateFromDirectory(dir, dir + ".zip", CompressionLevel.Fastest, includeBaseDirectory: false);
                Directory.Delete(dir, true);
            }
            // a zip that holds one folder holding everything ("Pack/README.txt", "Pack/mods/..."): that folder IS the pack
            var top = tmp;
            while (Directory.GetFiles(top).Length == 0 && Directory.GetDirectories(top) is [var only]) top = only;
            // (and its name is the pack's, better than a download's file name: "Test Bow Pack", not "test-bow-pack")
            if (name is null && top != tmp) title = Safe(Path.GetFileName(top));
            // ⚠ THE SAME PACK UNZIPPED BY HAND, ITS MODS MOVED OUT (the readme said to: "copy everything inside mods into the
            // launcher's mods folder") leaves a folder of that name with only the readme and pictures in it. That one is
            // filled again rather than a "(2)" made beside it.
            string folder, dest;
            if (Directory.Exists(Path.Combine(modsDir, title)) && ModsIn(Path.Combine(modsDir, title)).Count == 0)
            {
                folder = title;
                dest = Path.Combine(modsDir, folder);
                MergeInto(top, dest);
            }
            else
            {
                folder = Free(modsDir, title);
                dest = Path.Combine(modsDir, folder);
                Directory.Move(top, dest);
            }

            // (a pack.json the pack came with is kept: what we know of it goes on top)
            JsonObject pack;
            try { pack = File.Exists(Path.Combine(dest, PackJson)) && JsonNode.Parse(File.ReadAllText(Path.Combine(dest, PackJson))) is JsonObject had ? had : new(); }
            catch { pack = new(); }
            foreach (var (k, v) in about ?? []) pack[k] = v?.DeepClone();
            if (pack["name"] is null || Str(pack, "name").Length == 0)
            {
                var readme = FromReadme(dest).Name;
                pack["name"] = name ?? (readme.Length > 0 ? readme : Pretty(folder));
            }
            pack["unpacked_from"] ??= Path.GetFileName(zipPath);
            // (its zip's MD5: GameBanana gives every file's, so a pack unpacked from a hand download is still found there, ApiUpdates)
            if (pack["source_md5"] is null)
                try { using var zs = File.OpenRead(zipPath); pack["source_md5"] = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(zs)).ToLowerInvariant(); } catch { }
            pack["unpacked"] = DateTime.Now.ToString("s");
            File.WriteAllText(Path.Combine(dest, PackJson), pack.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return new(folder + "/", true, ModsIn(dest).Count, pack["name"]?.ToString() ?? folder);
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
    }

    /// <summary>Every file of one folder moved into another (the same names replaced), folders and all.</summary>
    static void MergeInto(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Move(f, Path.Combine(to, Path.GetFileName(f)), overwrite: true);
        foreach (var d in Directory.GetDirectories(from)) MergeInto(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>The one mod out of a zip that only wraps it, into mods/ under its own name.</summary>
    static Unpacked Unwrap(ZipArchive z, string inner, string modsDir, Action<string>? said)
    {
        var stem = Safe(Path.GetFileNameWithoutExtension(inner.TrimEnd('/')));
        var file = Free(modsDir, stem, ".zip");
        var dest = Path.Combine(modsDir, file);
        var part = dest + ".part";
        said?.Invoke($"Unpacking {stem}…");
        try
        {
            if (!inner.EndsWith('/'))
            {
                using var src = z.GetEntry(inner)!.Open();
                using var dst = File.Create(part);
                src.CopyTo(dst);
            }
            else
            {
                // a folder mod: its files, with the folder taken off the front of every name
                using var dst = new ZipArchive(File.Create(part), ZipArchiveMode.Create);
                foreach (var e in z.Entries)
                {
                    var rel = e.FullName.Replace('\\', '/');
                    if (!rel.StartsWith(inner, StringComparison.OrdinalIgnoreCase) || rel.EndsWith('/')) continue;
                    using var o = dst.CreateEntry(rel[inner.Length..], CompressionLevel.Fastest).Open();
                    using var i = e.Open();
                    i.CopyTo(o);
                }
            }
            File.Move(part, dest);
        }
        finally { try { if (File.Exists(part)) File.Delete(part); } catch { } }
        return new(file, false, 1, stem);
    }

    /// <summary>A name with nothing in it Windows refuses, nor a dot or space at the end.</summary>
    static string Safe(string name)
    {
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        name = name.Trim().TrimEnd('.', ' ').TrimStart('.');
        return name.Length == 0 ? "Mod pack" : name.Length > 80 ? name[..80].TrimEnd() : name;
    }

    /// <summary>A name in mods/ that nothing has yet: "Pack", else "Pack (2)", "Pack (3)"...</summary>
    static string Free(string modsDir, string stem, string ext = "")
    {
        for (int i = 1; ; i++)
        {
            var n = i == 1 ? stem + ext : $"{stem} ({i}){ext}";
            var p = Path.Combine(modsDir, n);
            if (!File.Exists(p) && !Directory.Exists(p)) return n;
        }
    }

    // ── taking one away ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Into the Recycle Bin, so a pack deleted by mistake (or a pack zip that was unpacked) can still be had back.
    /// </summary>
    /// <returns>Whether it went to the Recycle Bin (false: it is still there).</returns>
    public static bool Recycle(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            else if (File.Exists(path))
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return !File.Exists(path) && !Directory.Exists(path);
        }
        catch { return false; }
    }
}
