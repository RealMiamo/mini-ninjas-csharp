namespace MiniNinjas.Mods;

/// <summary>
/// Keeps the launcher's own copy of the game in step with the real install.
/// </summary>
public static class GameMirror
{
    /// <summary>
    /// Copy only what differs, then drop the delivery state for anything that was overwritten.
    /// </summary>
    /// <remarks>
    /// ⚠ THE MIRROR AND THE DELIVERY FIGHT OVER THE SAME FILES. A patched archive necessarily
    /// differs from its source, so the next run's mirror copies the UNPATCHED one back over it —
    /// and the deliverer then skips that archive, because the fingerprint it recorded still matches
    /// what the mod wants. The result is a game that loads clean levels while the launcher reports
    /// success, which is exactly how a mesh swap "stopped showing up" after the second launch.
    /// <para>
    /// Clearing the state for whatever was actually overwritten makes this self-correcting, and it
    /// covers the copy being changed by anything else too, not only by us.
    /// </para>
    /// </remarks>
    /// <param name="progress">Bytes copied and bytes to copy, as it goes. The first launch on a PC
    /// copies the WHOLE game (7.6 GB, minutes on a laptop); without this it just looked hung.</param>
    public static (int copied, int invalidated) Sync(string src, string dst, DeliveryState state,
        Action<long, long>? progress = null)
    {
        Directory.CreateDirectory(dst);
        int copied = 0, invalidated = 0;
        var todo = new List<(FileInfo From, FileInfo To, string Key, string Stamp, bool Delivered)>();
        foreach (var s in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, s);
            var key = rel.Replace(Path.DirectorySeparatorChar, '/');
            if (WrittenByTheConsole(key)) continue;
            var d = Path.Combine(dst, rel);
            var fi = new FileInfo(s);
            var di = new FileInfo(d);

            // ⚠ LEAVE THE DELIVERY'S OWN FILES ALONE. A patched archive always differs from its
            // source, so comparing it against the source would re-copy it on EVERY launch and the
            // deliverer would then have to re-patch all of them — the exact per-launch cost this
            // design exists to avoid. What is tracked instead is the SOURCE's own size and time as
            // of when we patched: unchanged source means our copy is still correct, whatever it
            // now looks like. If the game itself is updated or verified, the stamp no longer
            // matches, the fresh file is copied in and the archive is re-patched.
            string stamp = $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";

            // a level's sound files and PC_Def.str with NEW SOUNDS in them (SoundSwap): left alone while they are as it left
            // them and the game's own has not changed since. ⚠ Else PC_Def.str (1.7 GB) was copied again at every launch.
            if (state.Sounds.TryGetValue(key, out var snd) && di.Exists)
            {
                if (snd.Source == stamp && di.Length == snd.Length &&
                    Math.Abs(di.LastWriteTimeUtc.Ticks - snd.Ticks) < TimeSpan.TicksPerSecond * 2) continue;
                state.Sounds.Remove(key);                   // (the game's own is newer, or ours was changed: as any other file)
            }
            if (state.ArchiveFingerprints.ContainsKey(key) && di.Exists)
            {
                if (state.SourceStamps.TryGetValue(key, out var had) && had == stamp) continue;
                // the source moved under us: take the new one and re-patch
                todo.Add((fi, di, key, stamp, true));
                continue;
            }

            // mtime is compared with a couple of seconds of slack: a copy does not reproduce it
            // exactly, and a strict compare would re-copy the whole game every single time
            if (di.Exists && di.Length == fi.Length &&
                Math.Abs((di.LastWriteTimeUtc - fi.LastWriteTimeUtc).TotalSeconds) < 2) continue;
            todo.Add((fi, di, key, stamp, false));
        }

        long total = todo.Sum(t => t.From.Length), done = 0;
        NeedSpace(dst, todo.Sum(t => t.From.Length - (t.To.Exists ? t.To.Length : 0)));
        foreach (var (from, to, key, stamp, delivered) in todo)
        {
            progress?.Invoke(done, total);
            Directory.CreateDirectory(to.DirectoryName!);
            File.Copy(from.FullName, to.FullName, true);
            copied++;
            done += from.Length;
            state.SourceStamps[key] = stamp;
            if (state.ArchiveFingerprints.Remove(key) || delivered) invalidated++;
        }
        if (total > 0) progress?.Invoke(total, total);
        return (copied, invalidated);
    }

    /// <summary>
    /// What the in-game console writes beside the game while it plays (its log, its notes): the copy's own, never the install's.
    /// </summary>
    /// <remarks>
    /// ⚠ AN overlay.log LEFT IN THE INSTALL (2026-12-16, a game started from there) WAS COPIED OVER THE COPY'S AT EVERY LAUNCH:
    /// it differs, as any log does. So the log only ever held the last game, and on 2026-12-23 the snow piles the author had put down
    /// in several levels (not saved) could not be read back from it. Only files at the top of the game folder.
    /// </remarks>
    public static bool WrittenByTheConsole(string key) =>
        !key.Contains('/') && (key.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                               || key.StartsWith("overlay", StringComparison.OrdinalIgnoreCase)
                               || key.StartsWith("p2_", StringComparison.OrdinalIgnoreCase)
                               || key.StartsWith("samurai_dump", StringComparison.OrdinalIgnoreCase));

    /// <summary>Stop before starting, with a sentence, rather than half way with the disk full.</summary>
    static void NeedSpace(string dst, long need)
    {
        if (need <= 0) return;
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dst))!).AvailableFreeSpace; }
        catch { return; }                          // a drive that will not say: let the copy find out
        const long slack = 200L << 20;
        if (free >= need + slack) return;
        throw new IOException($"The launcher makes its own copy of the game, and drive {Path.GetPathRoot(Path.GetFullPath(dst))} " +
            $"is too full for it: {need / 1073741824.0:0.0} GB needed, {free / 1073741824.0:0.0} GB free. " +
            "Free some space, or move the launcher's folder to another drive.");
    }
}
