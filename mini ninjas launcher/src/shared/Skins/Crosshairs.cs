using System.IO.Compression;
using System.Text;
using MiniNinjas.Data;

namespace MiniNinjas.Launcher.Skins;

/// <summary>Whose crosshair is which: <paramref name="Who"/> is <see cref="Crosshair.Global"/> or a ninja (<see cref="NinjaDef.Key"/>).</summary>
/// <param name="Look">The crosshair as text (<see cref="Crosshair.ToString"/>), or <see cref="Crosshair.Game"/>.</param>
/// <param name="Own">A ninja's own is used instead of the global one. (It is kept when it is switched off, for when it comes back on.)</param>
public sealed record AimRow(string Who, string Look, bool Own = false);

/// <summary>A crosshair kept under a name, to start from again.</summary>
public sealed record CrosshairRow(string Id, string Name, string Look, DateTime Added);

/// <summary>
/// The crosshairs: one for everybody, each ninja's own if they want one, and the ones kept under a name.
/// In skins.db, and written out for the in-game console (overlay_crosshair.txt beside the game) whenever
/// they change: a game that is running changes over within a second.
/// </summary>
public sealed class Crosshairs
{
    readonly Table<AimRow> _aim;
    readonly Table<CrosshairRow> _kept;
    readonly string _appDir;

    internal Crosshairs(Database db, string appDir)
    {
        _appDir = appDir;
        _aim = db.Table<AimRow>("aim", r => r.Who);
        _kept = db.Table<CrosshairRow>("crosshairs", r => r.Id);
    }

    /// <summary>The crosshair <paramref name="who"/> has: for a ninja, their own, even while it is not used.</summary>
    public string Look(string who) => _aim.Get(who)?.Look ?? (who == Crosshair.Global ? Crosshair.Game : Look(Crosshair.Global));

    /// <summary>Does this ninja aim with their own?</summary>
    public bool Own(string who) => who != Crosshair.Global && _aim.Get(who)?.Own == true;

    /// <summary>What this ninja really aims with.</summary>
    public string Used(string who) => Own(who) ? Look(who) : Look(Crosshair.Global);

    /// <summary>Whose crosshair is changed when <paramref name="ninja"/>'s is: theirs, or everybody's.</summary>
    public string Whose(string ninja) => Own(ninja) ? ninja : Crosshair.Global;

    public void Set(string who, string look) => _aim.Put(new(who, look, Own(who)));

    /// <summary>A ninja's own on or off. The first time it is on it begins as the global one.</summary>
    public void SetOwn(string who, bool own)
    {
        if (who == Crosshair.Global) return;
        _aim.Put(new(who, Look(who), own));
    }

    // ── kept ones ───────────────────────────────────────────────────────────────────────────

    public List<CrosshairRow> Kept() => [.. _kept.All().OrderBy(k => k.Added)];

    public CrosshairRow Keep(string look)
    {
        var had = _kept.All();
        int n = 1;
        while (had.Any(k => string.Equals(k.Name, $"Crosshair {n}", StringComparison.OrdinalIgnoreCase))) n++;
        var row = new CrosshairRow(Guid.NewGuid().ToString("N")[..10], $"Crosshair {n}", look, DateTime.UtcNow);
        _kept.Put(row);
        return row;
    }

    public CrosshairRow? Rename(string id, string name) =>
        string.IsNullOrWhiteSpace(name) ? _kept.Get(id) : _kept.Change(id, k => k with { Name = name.Trim() });

    public void Forget(string id) => _kept.Remove(id);

    // ── for the game ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tell the in-game console (beside the game in <paramref name="gameDir"/>). ⚠ Written at every launch,
    /// also when it is all the game's own: the console only looks for crosshairs to change when the file is
    /// there as the game starts, and a crosshair may be made while it runs.
    /// </summary>
    public void Write(string gameDir)
    {
        var text = new StringBuilder($"{Crosshair.Global}={Look(Crosshair.Global)}\r\n");
        foreach (var n in NinjaParts.All) if (Own(n.Key)) text.Append($"{n.Key}={Look(n.Key)}\r\n");
        Directory.CreateDirectory(gameDir);
        var path = Path.Combine(gameDir, "overlay_crosshair.txt");
        // (the console may be reading it this very moment)
        for (int tries = 0; ; tries++)
            try { File.WriteAllText(path, text.ToString()); return; }
            catch (IOException) when (tries < 5) { Thread.Sleep(40); }
    }

    // ── the game's own picture ──────────────────────────────────────────────────────────────

    const string Name = "Userinterface/Crosshairs/Crosshair_Add_01";

    /// <summary>The game's crosshair, <see cref="Crosshair.Side"/> wide, four bytes a point, red first; null if it is not there.</summary>
    /// <remarks>Out of the first level's textures (the same in every level), kept in cache/ninjas after the first time.</remarks>
    public byte[]? GamePicture(string gamePath)
    {
        const int size = Crosshair.Side * Crosshair.Side * 4;
        var file = Path.Combine(_appDir, "cache", "ninjas", "crosshair.rgba");
        try { if (new FileInfo(file).Length == size) return File.ReadAllBytes(file); } catch { }
        try
        {
            var dir = Path.Combine(gamePath, "Scenes", "Locations", "C01");
            foreach (var path in Directory.EnumerateFiles(dir, "*.zip").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (Path.GetFileName(path).Contains("loader", StringComparison.OrdinalIgnoreCase)) continue;
                using var z = ZipFile.OpenRead(File.Exists(path + ".ORIG") ? path + ".ORIG" : path);
                var tex = z.Entries.FirstOrDefault(e => e.FullName.EndsWith(".tex", StringComparison.OrdinalIgnoreCase));
                if (tex is null) continue;
                byte[] all;
                using (var s = tex.Open()) { using var ms = new MemoryStream(); s.CopyTo(ms); all = ms.ToArray(); }
                // the name, a nought, how many bytes, and the points (uncompressed: "ABGRABGR" in its header)
                var key = Encoding.ASCII.GetBytes(Name + "\0");
                int at = all.AsSpan().IndexOf(key);
                if (at < 0) continue;
                at += key.Length;
                if (at + 4 + size > all.Length || BitConverter.ToInt32(all, at) != size) continue;
                var px = all.AsSpan(at + 4, size).ToArray();
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, px);
                return px;
            }
        }
        catch { }
        return null;
    }
}
