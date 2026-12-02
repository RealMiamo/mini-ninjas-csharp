namespace MiniNinjas.Studio.IO;

/// <summary>
/// The studio's copy of the game's own level archives — the source every other feature reads from.
/// </summary>
/// <remarks>
/// Props, textures, entities and materials all come out of the shipped level zips. They are copied
/// into <c>game assets/</c> once, with their <c>Scenes/Locations/…</c> structure preserved, so the
/// studio never reads or writes inside the player's installation.
/// <para>
/// ⚠ THE GAME FOLDER IS ONLY EVER READ. Everything the studio produces goes to its own folders or
/// to a mod zip; the launcher is what installs into a game. Keeping that one-way is what makes it
/// safe to point the studio at a real install.
/// </para>
/// <para>
/// Folder names match the Python studio's (<c>game assets/</c>) so an existing studio folder keeps
/// working; they are user data and the updater refuses to touch them.
/// </para>
/// </remarks>
public static class GameAssets
{
    /// <summary>Does this folder hold a Mini Ninjas install?</summary>
    public static bool IsGame(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path!, "ninja.exe"));

    /// <summary>Every level archive in an install, as full paths.</summary>
    public static List<string> LevelZips(string gamePath)
    {
        var loc = Path.Combine(gamePath, "Scenes", "Locations");
        if (!Directory.Exists(loc)) return [];
        return [.. Directory.EnumerateFiles(loc, "*.zip", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>What has already been imported: scene code → how many archives.</summary>
    public static Dictionary<string, int> Imported(string assetsDir)
    {
        var outv = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var loc = Path.Combine(assetsDir, "Scenes", "Locations");
        if (!Directory.Exists(loc)) return outv;
        foreach (var dir in Directory.GetDirectories(loc))
            outv[Path.GetFileName(dir)] = Directory.GetFiles(dir, "*.zip").Length;
        return outv;
    }

    public sealed record Progress(int Done, int Total, string Current, bool Finished, string? Error);

    /// <summary>
    /// Copy the level archives out of an install.
    /// </summary>
    /// <remarks>
    /// ⚠ UNCHANGED FILES ARE SKIPPED. A full import is ~1 GB; re-copying it because one archive is
    /// new would make "Import assets" a coffee break and discourage ever pressing it. Length plus
    /// last-write time is the same test the launcher's own mirror uses.
    /// <para>
    /// ⚠ COPIED VIA A TEMPORARY NAME. Interrupting a plain copy leaves a truncated zip that reads
    /// as a corrupt level later, a long way from the cause.
    /// </para>
    /// </remarks>
    public static void Import(string gamePath, string assetsDir, Action<Progress> report,
                              CancellationToken cancel = default)
    {
        if (!IsGame(gamePath))
        {
            report(new Progress(0, 0, "", true, "ninja.exe is not in that folder"));
            return;
        }
        var zips = LevelZips(gamePath);
        if (zips.Count == 0)
        {
            report(new Progress(0, 0, "", true, @"no level archives under Scenes\Locations"));
            return;
        }

        int done = 0, copied = 0;
        foreach (var src in zips)
        {
            if (cancel.IsCancellationRequested)
            {
                report(new Progress(done, zips.Count, "", true, "cancelled"));
                return;
            }
            try
            {
                var rel = Path.GetRelativePath(gamePath, src);
                var dst = Path.Combine(assetsDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

                var si = new FileInfo(src);
                var di = new FileInfo(dst);
                bool same = di.Exists && di.Length == si.Length
                            && di.LastWriteTimeUtc == si.LastWriteTimeUtc;
                if (!same)
                {
                    var tmp = dst + ".part";
                    File.Copy(src, tmp, overwrite: true);
                    File.SetLastWriteTimeUtc(tmp, si.LastWriteTimeUtc);
                    File.Move(tmp, dst, overwrite: true);
                    copied++;
                }
                done++;
                report(new Progress(done, zips.Count, Path.GetFileName(src), false, null));
            }
            catch (Exception e)
            {
                report(new Progress(done, zips.Count, Path.GetFileName(src), true, e.Message));
                return;
            }
        }
        report(new Progress(done, zips.Count,
            copied == 0 ? "already up to date" : $"{copied} archive(s) copied", true, null));
    }
}
