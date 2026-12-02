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
    public static (int copied, int invalidated) Sync(string src, string dst, DeliveryState state)
    {
        Directory.CreateDirectory(dst);
        int copied = 0, invalidated = 0;
        foreach (var s in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, s);
            var key = rel.Replace(Path.DirectorySeparatorChar, '/');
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
            if (state.ArchiveFingerprints.ContainsKey(key) && di.Exists)
            {
                if (state.SourceStamps.TryGetValue(key, out var had) && had == stamp) continue;
                // the source moved under us: take the new one and re-patch
                File.Copy(s, d, true);
                copied++;
                state.ArchiveFingerprints.Remove(key);
                state.SourceStamps[key] = stamp;
                invalidated++;
                continue;
            }

            // mtime is compared with a couple of seconds of slack: a copy does not reproduce it
            // exactly, and a strict compare would re-copy the whole game every single time
            if (di.Exists && di.Length == fi.Length &&
                Math.Abs((di.LastWriteTimeUtc - fi.LastWriteTimeUtc).TotalSeconds) < 2) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(d)!);
            File.Copy(s, d, true);
            copied++;
            state.SourceStamps[key] = stamp;
            if (state.ArchiveFingerprints.Remove(key)) invalidated++;
        }
        return (copied, invalidated);
    }
}
