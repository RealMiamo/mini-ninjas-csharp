using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// The studio's updater: a port of the STUDIO half of scripts/python/app_update.py, with the same
/// rules, file names and package format, so an install that came from the Python studio and one
/// that started as C# keep ONE history and either app's packages install on either.
/// <list type="bullet">
/// <item>An update zip carries <c>skeleton.json</c> ({app, version, files, notes}); without one it is
/// refused. Releases are wrapped in one folder (stripped), so the zip people unpack by hand is the
/// same file the updater installs.</item>
/// <item>The studio OWNS only {exe, README.txt, help} -- an ALLOWLIST. Everything else beside it
/// (levels/, mods/, game assets/, the entity catalogue, the settings) is the user's and is never
/// written or deleted. A package that asks for anything else is rejected WHOLE.</item>
/// <item>delete = what the install recorded (studio_files.json) minus what the package brings,
/// only in folders the package ships into. Files are written to .part and moved in; the running
/// exe is renamed to .old (Windows allows that) and swept at the next start.</item>
/// <item>GameBanana is the release feed: its page lists every file with size and MD5, which both
/// finds the newest version and verifies the download before anything is unpacked.</item>
/// </list>
/// </summary>
public static class StudioUpdate
{
    /// <summary>
    /// ⚠ THE STUDIO'S VERSION -- bump it for a release, by 0.1, never skipping a number. The C# studio
    /// continues the Python studio's numbers (last Python: 1.4; first C#: 1.5 -- The author 2026-12-06: "the
    /// V number is just 0.1 higher then python version no skipping numbers") because it replaces it:
    /// the Python studio's update button installs it. Shown in the title, compared by the update check, and written into every
    /// mod it exports ("studio_version", each level's "made_with").
    /// </summary>
    public const string Version = "1.8";

    public const string App = "studio";
    public const string Manifest = "studio_files.json";
    public const string ExeName = "Mini Ninjas Mod Studio.exe";
    public const string SkeletonInZip = "skeleton.json";
    public const string GameBananaPage = "https://gamebanana.com/tools/23547";
    public const string FileHint = "studio";
    const string GameBananaApi = "https://gamebanana.com/apiv11";

    static readonly HashSet<string> Owns = new(StringComparer.Ordinal) { ExeName, "README.txt", "help" };
    static readonly HashSet<string> UserPaths = new(StringComparer.Ordinal)
    {
        "levels", "mods", "shaders", "entity catalogue", "entity library", "game assets",
        "exported level textures", "src", "ModdedGame", "achievements",
        "config.json", "mod_studio_settings.json", "staged_levels.json",
        "gamebanana_links.json", "shader_presets.json", "shader_presets_index.json",
        "globalUserSaveFile", "launcher_files.json", "studio_files.json",
    };

    public static string Norm(string rel) => rel.Replace('\\', '/').Trim('/');

    // ── the skeleton ────────────────────────────────────────────────────────────────────────

    public sealed record Skeleton(string Version, HashSet<string> Files);

    public static Skeleton ReadSkeleton(string appDir)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path.Combine(appDir, Manifest))) is JsonObject d)
            {
                foreach (var f in d["files"] as JsonArray ?? []) if (f?.GetValueKind() == JsonValueKind.String) files.Add(Norm(f.ToString()));
                if (d["dirs"] is JsonObject dirs)
                    foreach (var (dir, names) in dirs)
                        foreach (var nm in names as JsonArray ?? []) if (nm?.GetValueKind() == JsonValueKind.String) files.Add(Norm(Path.Combine(dir, nm.ToString())));
                return new Skeleton(d["version"]?.ToString() ?? "", files);
            }
        }
        catch { }
        return new Skeleton("", files);
    }

    public static void WriteSkeleton(string appDir, string version, IEnumerable<string> files)
    {
        var p = Path.Combine(appDir, Manifest);
        JsonObject d;
        try { d = JsonNode.Parse(File.ReadAllText(p)) as JsonObject ?? []; } catch { d = []; }
        d["app"] = App;
        d["version"] = version;
        d["files"] = new JsonArray([.. files.Select(Norm).Distinct().OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)x)]);
        File.WriteAllText(p, d.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// At start: make sure this install has a record for the next update to clean against. An
    /// existing record is EXTENDED (with the app's own named files that exist), never replaced;
    /// owned FOLDERS are not walked, so a file the user dropped in one is never claimed.
    /// </summary>
    public static void SeedSkeleton(string appDir, string version)
    {
        try
        {
            var have = ReadSkeleton(appDir);
            var files = new HashSet<string>(have.Files, StringComparer.Ordinal);
            foreach (var e in Owns) if (File.Exists(Path.Combine(appDir, e)) && Refusal(e) is null) files.Add(e);
            if (files.SetEquals(have.Files) && have.Version == version) return;
            WriteSkeleton(appDir, version, files);
        }
        catch { }
    }

    /// <summary>At start: the .old copy an update moved aside (the Python studio's too -- same name).</summary>
    public static List<string> SweepRetired(string appDir)
    {
        var gone = new List<string>();
        var exe = Path.Combine(appDir, ExeName);
        var old = exe + ".old";
        try { if (File.Exists(old) && File.Exists(exe)) { File.Delete(old); gone.Add(Path.GetFileName(old)); } } catch { }
        return gone;
    }

    static string? Refusal(string rel)
    {
        var r = Norm(rel);
        if (r.Length == 0 || r is "." or "..") return "empty path";
        if (rel.StartsWith('/') || r.Split('/').Contains("..")) return "path escapes the app folder";
        if (Path.IsPathRooted(r) || (r.Length > 1 && r[1] == ':')) return "absolute path";
        if (r == SkeletonInZip) return "the skeleton itself is not installed";
        var top = r.Split('/')[0];
        if (UserPaths.Contains(top) || UserPaths.Contains(r)) return top + " is user data";
        if (!Owns.Contains(r) && !Owns.Contains(top)) return top + " is not part of the studio";
        return null;
    }

    // ── reading a package ───────────────────────────────────────────────────────────────────

    public sealed record Package(string App, string Version, List<string> Files, HashSet<string> Present, string Notes, string Prefix);

    static string StripPrefix(List<string> names)
    {
        var tops = names.Where(n => n.Length > 0 && !n.StartsWith('/')).Select(n => n.Split('/')[0]).Distinct().ToList();
        if (tops.Count != 1 || names.Contains(tops[0])) return "";
        return tops[0] + "/";
    }

    public static Package ReadPackage(string zip)
    {
        using var z = ZipFile.OpenRead(zip);
        var names = z.Entries.Select(e => Norm(e.FullName)).ToList();
        string prefix = "";
        var entry = names.FirstOrDefault(n => n.Equals(SkeletonInZip, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            prefix = StripPrefix(names);
            if (prefix.Length > 0) entry = names.FirstOrDefault(n => n.Equals(prefix + SkeletonInZip, StringComparison.OrdinalIgnoreCase));
        }
        if (entry is null) throw new InvalidDataException($"this zip has no {SkeletonInZip}, so it is not an update package");
        var ze = z.Entries.First(e => Norm(e.FullName) == entry);
        using var s = ze.Open(); using var sr = new StreamReader(s);
        var d = JsonNode.Parse(sr.ReadToEnd()) as JsonObject ?? throw new InvalidDataException("skeleton.json is not an object");
        var declared = (d["files"] as JsonArray ?? []).Where(x => x?.GetValueKind() == JsonValueKind.String).Select(x => Norm(x!.ToString())).ToList();
        var present = z.Entries.Select(e => Norm(e.FullName)).Where(n => !n.EndsWith('/') && n.StartsWith(prefix, StringComparison.Ordinal)).Select(n => n[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
        return new Package(d["app"]?.ToString() ?? "", d["version"]?.ToString() ?? "", declared, present, d["notes"]?.ToString() ?? "", prefix);
    }

    static List<(int Kind, int N)> VersionKey(string v) =>
        [.. v.Replace('-', '.').Split('.').Select(p => int.TryParse(p, out var n) && p.All(char.IsDigit) ? (0, n) : (1, 0))];

    /// <summary>Numeric version order, so 1.10 lands after 1.9 (app_update.version_key).</summary>
    public static bool IsNewer(string candidate, string installed)
    {
        var a = VersionKey(candidate); var b = VersionKey(installed);
        for (int i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            if (i >= a.Count) return false;
            if (i >= b.Count) return true;
            int c = a[i].CompareTo(b[i]);
            if (c != 0) return c > 0;
        }
        return false;
    }

    // ── the plan ────────────────────────────────────────────────────────────────────────────

    public sealed class Plan
    {
        public string From = "", To = "", Notes = "", Zip = "", Rejected = "";
        public List<string> Add = [], Replace = [], Delete = [], Missing = [], Written = [], Deleted = [], Retired = [];
        public List<(string Path, string Why)> Refused = [], NotDeleted = [];
        public List<(string Path, string Error)> Errors = [];
        public int Keep;
    }

    public static Plan MakePlan(string appDir, string zip)
    {
        var pkg = ReadPackage(zip);
        var have = ReadSkeleton(appDir);
        if (pkg.App.Length > 0 && pkg.App != App) throw new InvalidDataException($"this package is for the {pkg.App}, not the studio");
        var p = new Plan { From = have.Version, To = pkg.Version, Notes = pkg.Notes, Zip = zip };
        foreach (var rel in pkg.Files)
        {
            if (Refusal(rel) is { } why) { p.Refused.Add((rel, why)); continue; }
            if (!pkg.Present.Contains(rel)) { p.Missing.Add(rel); continue; }
            (File.Exists(Path.Combine(appDir, rel)) ? p.Replace : p.Add).Add(rel);
        }
        var incoming = pkg.Files.ToHashSet(StringComparer.Ordinal);
        var incomingCi = pkg.Files.Select(x => x.ToLowerInvariant()).ToHashSet();
        var scopes = pkg.Files.Select(x => Path.GetDirectoryName(x)?.Replace('\\', '/') ?? "").ToHashSet();
        foreach (var rel in have.Files.Where(f => !incoming.Contains(f)).OrderBy(f => f, StringComparer.Ordinal))
        {
            if (incomingCi.Contains(rel.ToLowerInvariant())) continue;
            var dir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            if (!scopes.Contains(dir)) { p.NotDeleted.Add((rel, "this update ships nothing into " + (dir.Length > 0 ? dir : "the app folder"))); continue; }
            if (Refusal(rel) is { } why) { p.NotDeleted.Add((rel, why)); continue; }
            if (File.Exists(Path.Combine(appDir, rel))) p.Delete.Add(rel);
        }
        try { p.Keep = Directory.EnumerateFiles(appDir, "*", SearchOption.AllDirectories).Count() - p.Replace.Count - p.Delete.Count; } catch { }
        return p;
    }

    /// <summary>Install a package whose plan was shown. All or nothing on refusals; files first, deletions last.</summary>
    public static Plan Apply(string appDir, string zip)
    {
        var p = MakePlan(appDir, zip);
        if (p.Refused.Count > 0) { p.Rejected = "this package asks to change files that do not belong to the studio: " + string.Join(", ", p.Refused.Take(4).Select(r => r.Path)); return p; }
        if (p.Add.Count + p.Replace.Count + p.Delete.Count == 0) { p.Rejected = "this package has nothing to install"; return p; }
        string? exeNow = null;
        try { exeNow = Environment.ProcessPath is { } pp ? Path.GetFullPath(pp) : null; } catch { }
        var prefix = ReadPackage(zip).Prefix;
        using (var z = ZipFile.OpenRead(zip))
        {
            var members = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var e in z.Entries)
            {
                var rel = Norm(e.FullName);
                if (prefix.Length > 0 && rel.StartsWith(prefix, StringComparison.Ordinal)) rel = rel[prefix.Length..];
                members[rel] = e;
            }
            foreach (var rel in p.Add.Concat(p.Replace))
            {
                var dst = Path.Combine(appDir, rel);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dst) ?? appDir);
                    var tmp = dst + ".part";
                    using (var src = members[rel].Open()) using (var outp = File.Create(tmp)) src.CopyTo(outp);
                    // Windows won't overwrite a running exe but will let it be renamed: move it aside
                    if (exeNow is not null && File.Exists(dst) && string.Equals(Path.GetFullPath(dst), exeNow, StringComparison.OrdinalIgnoreCase))
                    {
                        var old = dst + ".old";
                        try { if (File.Exists(old)) File.Delete(old); } catch { }
                        File.Move(dst, old);
                        p.Retired.Add(Norm(Path.GetRelativePath(appDir, old)));
                    }
                    File.Move(tmp, dst, overwrite: true);
                    p.Written.Add(rel);
                }
                catch (Exception e)
                {
                    p.Errors.Add((rel, e.Message));
                    try { if (File.Exists(dst + ".part")) File.Delete(dst + ".part"); } catch { }
                }
            }
        }
        foreach (var rel in p.Delete)
        {
            try { File.Delete(Path.Combine(appDir, rel)); p.Deleted.Add(rel); }
            catch (Exception e) { p.Errors.Add((rel, e.Message)); }
        }
        foreach (var dir in p.Delete.Select(x => Path.GetDirectoryName(x) ?? "").Where(x => x.Length > 0).Distinct().OrderByDescending(x => x.Length))
            try { var d = Path.Combine(appDir, dir); if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
        if (p.Errors.Count == 0) WriteSkeleton(appDir, p.To, p.Add.Concat(p.Replace));
        else WriteSkeleton(appDir, p.From.Length > 0 ? p.From : p.To, ReadSkeleton(appDir).Files.Concat(p.Written));
        return p;
    }

    // ── GameBanana ──────────────────────────────────────────────────────────────────────────

    /// <summary>The version in a release filename: "V1.5" / "v1.5", or the undotted "v19" = 1.9.</summary>
    public static string? VersionFromFilename(string? name)
    {
        var s = name ?? "";
        var m = Regex.Match(s, @"v(\d{1,2}\.\d{1,3})", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value;
        m = Regex.Match(s, @"v(\d{2,4})(?=[^\d]|$)", RegexOptions.IgnoreCase);
        if (m.Success) { var d = m.Groups[1].Value; return d[..^1] + "." + d[^1]; }
        return null;
    }

    static (string? Kind, int Id) ParsePage(string url)
    {
        var m = Regex.Match(url ?? "", @"gamebanana\.com/(tools?|mods?|wips?)/(\d+)", RegexOptions.IgnoreCase);
        if (!m.Success) return int.TryParse((url ?? "").Trim(), out var n) ? ("Tool", n) : (null, 0);
        var k = m.Groups[1].Value.ToLowerInvariant();
        return (k.StartsWith("tool") ? "Tool" : k.StartsWith("mod") ? "Mod" : "Wip", int.Parse(m.Groups[2].Value));
    }

    public sealed record Release(string Version, string File, string Url, long Size, string Md5);

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>The newest studio release on its GameBanana page, or null when it has none.</summary>
    public static async Task<Release?> LatestAsync(string page)
    {
        var (kind, id) = ParsePage(page);
        if (kind is null) throw new ArgumentException("that does not look like a GameBanana page link");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{GameBananaApi}/{kind}/{id}/ProfilePage");
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        using var resp = await Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var d = JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonObject;
        Release? best = null;
        foreach (var f in (d?["_aFiles"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var file = f["_sFile"]?.ToString() ?? "";
            if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !file.Contains(FileHint, StringComparison.OrdinalIgnoreCase)) continue;
            var v = (f["_sVersion"]?.ToString() ?? "").Trim();
            if (v.Length == 0) v = VersionFromFilename(file) ?? "";
            if (v.Length == 0) continue;
            if (best is null || IsNewer(v, best.Version))
                best = new Release(v, file, f["_sDownloadUrl"]?.ToString() ?? "", f["_nFilesize"]?.GetValue<long>() ?? 0, (f["_sMd5Checksum"]?.ToString() ?? "").ToLowerInvariant());
        }
        return best;
    }

    /// <summary>Fetch an update zip and verify it against the size and MD5 the page reported, before anything is unpacked.</summary>
    public static async Task<string> DownloadAsync(Release r)
    {
        var dir = Path.Combine(Path.GetTempPath(), "mn_studio_update_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var dst = Path.Combine(dir, "update.zip");
        using (var req = new HttpRequestMessage(HttpMethod.Get, r.Url))
        {
            req.Headers.UserAgent.ParseAdd("MiniNinjasModTools");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            using var s = await resp.Content.ReadAsStreamAsync();
            using var f = File.Create(dst);
            await s.CopyToAsync(f);
        }
        long got = new FileInfo(dst).Length;
        if (r.Size > 0 && got != r.Size) throw new InvalidDataException($"download is incomplete ({got} of {r.Size} bytes) — check your connection and try again");
        if (r.Md5.Length > 0)
        {
            using var f = File.OpenRead(dst);
            var h = Convert.ToHexString(MD5.HashData(f)).ToLowerInvariant();
            if (h != r.Md5) throw new InvalidDataException("download failed its checksum — it may have been corrupted in transit; try again");
        }
        try { using var _ = ZipFile.OpenRead(dst); } catch { throw new InvalidDataException("the download is not a zip"); }
        return dst;
    }

    /// <summary>Make an update package (the release step): files + skeleton.json, wrapped in one folder.</summary>
    public static void BuildPackage(string version, string root, IEnumerable<string> files, string outZip, string notes, string folder)
    {
        var list = files.Select(Norm).ToList();
        var bad = list.Where(f => Refusal(f) is not null).ToList();
        if (bad.Count > 0) throw new InvalidOperationException("these paths may not be shipped in an update: " + string.Join("; ", bad.Select(b => $"{b} ({Refusal(b)})")));
        var pre = folder.Length > 0 ? folder.Trim('/') + "/" : "";
        if (File.Exists(outZip)) File.Delete(outZip);
        using var z = ZipFile.Open(outZip, ZipArchiveMode.Create);
        var sk = new JsonObject { ["app"] = App, ["version"] = version, ["files"] = new JsonArray([.. list.Select(x => (JsonNode?)x)]), ["notes"] = notes };
        using (var w = new StreamWriter(z.CreateEntry(pre + SkeletonInZip).Open())) w.Write(sk.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        foreach (var rel in list) z.CreateEntryFromFile(Path.Combine(root, rel), pre + rel, CompressionLevel.Optimal);
    }
}
