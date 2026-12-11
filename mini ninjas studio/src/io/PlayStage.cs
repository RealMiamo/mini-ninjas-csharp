using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// What Mod Studio's Build &amp; Play put into the game, recorded IN the game folder so that whoever
/// starts the game next can take it out again: a Build &amp; Play level is in the game only for the
/// session Build &amp; Play started.
/// </summary>
/// <remarks>
/// (the author 2026-12-08: "the mod studio build and play levels are only supposed too show in the game when
/// u click on build and play for them, they arent supposed too just be in the game".) The studio adds
/// what it built (<see cref="Add"/>) and puts those levels on the game menu's Custom levels page for
/// that one launch. The launcher's Launch removes all of it (<see cref="Clear"/>) before the game
/// starts, and its menu lists only the levels of enabled mods.
/// <para>
/// ⚠ THE RECORD IS IN THE GAME FOLDER, not beside the studio. The launcher has no way to find the studio,
/// but both of them know the folder they share.
/// </para>
/// <para>
/// ⚠ ONLY BUILD &amp; PLAY'S OWN FILES ARE EVER DELETED: <c>Scenes/Locations/Snn/&lt;name&gt;.zip|.WAV|.WHD</c>,
/// the only shape <see cref="LevelBuild.CodeFor"/> gives them, and nothing the caller says it owns. A record
/// is a file anyone could edit, so a path that does not fit that shape is never deleted.
/// </para>
/// </remarks>
public static class PlayStage
{
    public const string RecordName = "studio_play_levels.json";

    public sealed record Level(string Code, string Name);

    static readonly Regex Ours = new(@"^Scenes/Locations/S\d\d/[^/\\:*?""<>|]+\.(zip|wav|whd)$", RegexOptions.IgnoreCase);

    static string RecordPath(string game) => Path.Combine(game, RecordName);

    /// <summary>A file's path in the record (relative to the game, forward slashes), or null if it is not one Build &amp; Play makes.</summary>
    static string? Rel(string game, string path)
    {
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(game), Path.GetFullPath(path)).Replace('\\', '/');
            return Ours.IsMatch(rel) ? rel : null;
        }
        catch { return null; }
    }

    /// <summary>A path from the record, back in the game folder -- or null if it does not fit the shape (or leaves the folder).</summary>
    static string? Full(string game, string rel)
    {
        if (!Ours.IsMatch(rel)) return null;
        var root = Path.GetFullPath(game).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    static (List<string> Files, List<Level> Levels) Read(string game)
    {
        var files = new List<string>();
        var levels = new List<Level>();
        try
        {
            if (File.Exists(RecordPath(game)) && JsonNode.Parse(File.ReadAllText(RecordPath(game))) is JsonObject o)
            {
                foreach (var f in o["files"] as JsonArray ?? [])
                    if (f?.ToString() is { Length: > 0 } s && Ours.IsMatch(s)) files.Add(s);
                foreach (var l in o["levels"] as JsonArray ?? [])
                    if (l is JsonObject lo && lo["code"]?.ToString() is { Length: 3 } c && lo["level"]?.ToString() is { Length: > 0 } n)
                        levels.Add(new Level(c, n));
            }
        }
        catch { }
        return (files, levels);
    }

    static void Write(string game, List<string> files, List<Level> levels)
    {
        var path = RecordPath(game);
        if (files.Count == 0) { try { File.Delete(path); } catch { } return; }
        var o = new JsonObject
        {
            ["note"] = "Levels Mod Studio's Build & Play put in this game. The launcher takes them out at Launch.",
            ["levels"] = new JsonArray([.. levels.Select(l => (JsonNode?)new JsonObject { ["level"] = l.Name, ["code"] = l.Code })]),
            ["files"] = new JsonArray([.. files.Select(f => (JsonNode?)f)]),
        };
        File.WriteAllText(path, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Record what a Build &amp; Play just put in the game. Added to what is already recorded (another
    /// build's files are still in the game until someone clears them), minus what is gone.
    /// </summary>
    public static void Add(string game, IEnumerable<string> files, IEnumerable<Level> levels)
    {
        var (had, hadLv) = Read(game);
        var all = new List<string>();
        foreach (var r in had.Concat(files.Select(f => Rel(game, f)).OfType<string>()))
            if (!all.Contains(r, StringComparer.OrdinalIgnoreCase) && Full(game, r) is { } p && File.Exists(p)) all.Add(r);
        var lv = new List<Level>();
        foreach (var l in hadLv.Concat(levels))
            if (!lv.Any(x => string.Equals(x.Name, l.Name, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Code, l.Code, StringComparison.OrdinalIgnoreCase))
                && all.Contains($"Scenes/Locations/{l.Code}/{l.Name}.zip", StringComparer.OrdinalIgnoreCase))
                lv.Add(l);
        Write(game, all, lv);
    }

    /// <summary>
    /// Take every recorded Build &amp; Play level out of the game. <paramref name="keep"/> names files
    /// something else owns (the launcher's delivered mod archives, by the same relative path): those stay.
    /// Returns how many levels went.
    /// </summary>
    public static int Clear(string game, Func<string, bool>? keep = null)
    {
        var (files, levels) = Read(game);
        if (files.Count == 0) { if (File.Exists(RecordPath(game))) Write(game, [], []); return 0; }
        var left = new List<string>();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int gone = 0;
        foreach (var r in files)
        {
            if (keep?.Invoke(r) == true || Full(game, r) is not { } p) continue;
            try
            {
                if (File.Exists(p))
                {
                    File.Delete(p);
                    if (p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) gone++;
                }
                dirs.Add(Path.GetDirectoryName(p)!);
            }
            catch { left.Add(r); }                   // still in the game: stays on the record for next time
        }
        foreach (var d in dirs)
            try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
        Write(game, left, [.. levels.Where(l => left.Contains($"Scenes/Locations/{l.Code}/{l.Name}.zip", StringComparer.OrdinalIgnoreCase))]);
        return gone;
    }
}
