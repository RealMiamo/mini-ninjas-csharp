using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MiniNinjas.Mods;

/// <summary>What the launcher did to one file of its game copy for new sounds, so that it can be undone exactly.</summary>
public sealed class SoundFileState
{
    /// <summary>What is in it now (a fingerprint). Empty while it is being changed: a launch cut short then is undone at the next.</summary>
    public string Want { get; set; } = "";
    /// <summary>Its size and time as the launcher left it: anything else means it was replaced since.</summary>
    public long Length { get; set; }
    public long Ticks { get; set; }
    /// <summary>The game's own file (size:time) at that moment, the way <see cref="GameMirror"/> stamps it. Null: a level a mod brought.</summary>
    public string? Source { get; set; }
    /// <summary>As it was before: its size and time, and for a .WAV what its head said the size was (-1: no such head).</summary>
    public long OrigLength { get; set; }
    public long OrigTicks { get; set; }
    public long OrigSize { get; set; } = -1;
    /// <summary>A .WHD: every head that was changed, as "place:base64" of how it was.</summary>
    public List<string>? OrigHeads { get; set; }
    /// <summary>PC_Def.str: where each new sound lies in it (place, bytes).</summary>
    public Dictionary<string, long[]>? Places { get; set; }
}

/// <summary>
/// NEW SOUNDS for the game's own (the author 2026-12-20: "on audio can you add hover audio file over an existing one too replace it for
/// a mod"): a mod's <c>changes.sounds</c>, put into the launcher's own copy of the game.
/// </summary>
/// <remarks>
/// How the game finds a sound (read in its code): each level has a .WHD (the names, and for each a head of 0x40 bytes: kind,
/// rate, bits, sizes, channels, where it lies, samples, block) and a .WAV, both read WHOLE into memory at their size on disk.
/// A sound marked 0x800000 is not in the .WAV: it is read from PC_Def.str while it plays, at the place its head gives
/// (0x400000 more: from the player's language's PC_*.str; the .str files' own tables are never read). So:
/// <list type="bullet">
/// <item>a sound kept in memory goes at the end of each level's .WAV that has it (and the .WAV's head gets the new size);</item>
/// <item>a streamed one goes at the end of PC_Def.str, once, for every level and every language;</item>
/// <item>and the heads in every .WHD that names it say where, as 16 bits (the game plays those as they are).</item>
/// </list>
/// ⚠ NOTHING ELSE IN THOSE FILES MOVES. Only adding at the end and writing heads in place is what makes undoing it exact (cut
/// back, the old heads back, the old file time back) without copying 1.7 GB from the game again; <see cref="GameMirror"/> leaves
/// the files alone while they are as this left them, and takes the game's own again when they are not.
/// </remarks>
public static class SoundSwap
{
    /// <summary>The "archive" a sound's change is filed under in a mod's changes (<see cref="Key"/>). It is no file.</summary>
    public const string Archive = "~sounds";

    /// <summary>The most a sound kept in memory may be: it is in memory with its level the whole time (the game's biggest is 2.4 MB).</summary>
    public const int MaxInMemory = 16 << 20;

    const string Stream = "PC_Def.str";
    const uint Streamed = 0x800000, Localized = 0x400000;

    public static string Name(string n) => n.Replace('\\', '/').Trim().TrimStart('/').ToLowerInvariant();
    public static OverrideKey Key(string name) => new(Archive, Name(name));

    /// <summary>One of a level's sounds: its name, and where its heads are in the .WHD.</summary>
    sealed record Named(string Name, List<int> Heads, bool IsStreamed, int Channels);

    static uint U(byte[] d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(at));

    /// <summary>The sounds a .WHD names, by their <see cref="Name"/>.</summary>
    static Dictionary<string, Named> ReadHeads(byte[] d)
    {
        var all = new Dictionary<string, Named>();
        for (int p = 16; p < d.Length && d[p] != 0;)
        {
            int end = Array.IndexOf(d, (byte)0, p);
            if (end < 0) break;
            var name = Name(Encoding.Latin1.GetString(d, p, end - p));
            int q = p + (end - p + 16 & ~15);
            var heads = new List<int>();
            for (; q + 0x40 <= d.Length && U(d, q) == 0 && U(d, q + 4) == p; q += 0x40) heads.Add(q);
            if (heads.Count == 0) throw new InvalidDataException($"not understood at 0x{p:x}");
            all.TryAdd(name, new Named(name, heads, (U(d, heads[0] + 8) & Streamed) != 0, (int)Math.Clamp(U(d, heads[0] + 0x1c), 1, 8)));
            p = q;
        }
        return all;
    }

    static bool IsNow(FileInfo f, SoundFileState r) =>
        f.Exists && f.Length == r.Length && Math.Abs(f.LastWriteTimeUtc.Ticks - r.Ticks) < TimeSpan.TicksPerSecond * 2;

    static string Stamp(string root, string rel) =>
        new FileInfo(Path.Combine(root, rel)) is { Exists: true } f ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}" : "";

    static string Hash(IEnumerable<string> parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts))), 0, 10);

    static long Align(long v, int to) => (v + to - 1) / to * to;

    /// <summary>
    /// Put a file back the way it was before (see <see cref="SoundFileState"/>). False when it is not as expected any more
    /// (something else changed it): then it has to come from the game or the mod again.
    /// </summary>
    static bool Undo(string path, SoundFileState r)
    {
        var f = new FileInfo(path);
        if (!f.Exists) return true;
        if (r.OrigHeads is { } heads)
        {
            if (f.Length != r.OrigLength) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            foreach (var h in heads)
            {
                int c = h.IndexOf(':');
                fs.Position = long.Parse(h[..c]);
                fs.Write(Convert.FromBase64String(h[(c + 1)..]));
            }
        }
        else
        {
            if (f.Length < r.OrigLength) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            fs.SetLength(r.OrigLength);
            if (r.OrigSize >= 0) { fs.Position = 4; fs.Write(BitConverter.GetBytes((uint)r.OrigSize)); }
        }
        File.SetLastWriteTimeUtc(path, new DateTime(r.OrigTicks, DateTimeKind.Utc));
        return true;
    }

    /// <summary>
    /// Before the game copy is brought up to date (<see cref="GameMirror.Sync"/>): what a launch that was cut short left half
    /// done is undone, or the file is given up so that the game's own (or the mod's) is put there again.
    /// </summary>
    public static void Recover(string target, DeliveryState state, Action<string>? log = null)
    {
        foreach (var (rel, r) in state.Sounds.ToList())
        {
            if (r.Want != "") continue;
            var path = Path.Combine(target, rel);
            bool ok;
            try { ok = Undo(path, r); } catch (Exception e) { log?.Invoke($"  {rel}: {e.Message}"); ok = false; }
            if (!ok)
            {
                try { File.Delete(path); } catch { }
                state.ArchiveFingerprints.Remove(rel);          // (a level a mod brought: written again by the deliverer)
            }
            state.Sounds.Remove(rel);
            log?.Invoke($"  {rel}: the last launch stopped while it was changing it, so it was put back");
        }
    }

    /// <summary>
    /// Make the game copy at <paramref name="target"/> play what <paramref name="want"/> asks for, and only that: what changed since
    /// the last launch is undone and done again, the rest is left as it is. After the deliverer (a level a mod brings is in by
    /// then). <paramref name="save"/> keeps <paramref name="state"/> on disk before a file is changed, so that a launch cut short
    /// can be undone (<see cref="Recover"/>).
    /// </summary>
    /// <param name="gameRoot">The game itself: its files' stamps (for <see cref="GameMirror"/>), and the files when one has to come again.</param>
    /// <returns>What it did, and what it could not, in sentences.</returns>
    public static List<string> Apply(string gameRoot, string target, Composed want, DeliveryState state, Action save, Action<string>? log = null)
    {
        var said = new List<string>();
        var wanted = new Dictionary<string, Ovr>();
        foreach (var (k, v) in want.Items) if (k.Archive == Archive && v.Bytes is not null) wanted[k.Entry] = v;

        // what was done before and has been replaced since (the game's own file, or a level a mod brought, again): as it is now
        foreach (var (rel, r) in state.Sounds.ToList())
            if (!IsNow(new FileInfo(Path.Combine(target, rel)), r)) state.Sounds.Remove(rel);

        // every level there is in the copy, and the sounds it names (the custom ones as well)
        var levels = new List<(string Head, string Wav, Dictionary<string, Named> Names)>();
        var scenes = Path.Combine(target, "Scenes");
        if (Directory.Exists(scenes))
            foreach (var whd in Directory.EnumerateFiles(scenes, "*.WHD", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
            {
                var wav = Path.ChangeExtension(whd, ".WAV");
                if (!File.Exists(wav)) continue;
                string Rel(string p) => Path.GetRelativePath(target, p).Replace(Path.DirectorySeparatorChar, '/');
                try { levels.Add((Rel(whd), Rel(wav), ReadHeads(File.ReadAllBytes(whd)))); }
                catch (Exception e) { said.Add($"{Rel(whd)} could not be read ({e.Message}): no new sounds in that level"); }
            }

        // each new sound once, as each place needs it (the channels of the sound it replaces)
        var ready = new Dictionary<(string, int), Fitted?>();
        Fitted? Ready(string name, int channels)
        {
            if (ready.TryGetValue((name, channels), out var b)) return b;
            try { var p = Wav.Fit(Wav.Read(wanted[name].Bytes!), channels); b = new Fitted(PcmBytes(p.Data), p.Rate); }
            catch (Exception e) { said.Add($"{name}: {e.Message}"); b = null; }
            return ready[(name, channels)] = b;
        }
        foreach (var n in wanted.Keys.Where(n => !levels.Any(l => l.Names.ContainsKey(n))))
            said.Add($"{n}: no level of the game has this sound, so the game never plays it");

        // ── the streamed ones: at the end of PC_Def.str ──
        var streamed = wanted.Keys.Where(n => levels.Any(l => l.Names.TryGetValue(n, out var x) && x.IsStreamed)).Order(StringComparer.Ordinal).ToList();
        string strWant = streamed.Count == 0 ? "" : Hash(streamed.Select(n => n + ":" + wanted[n].Hash));
        state.Sounds.TryGetValue(Stream, out var sr);
        if ((sr?.Want ?? "") != strWant)
        {
            var path = Path.Combine(target, Stream);
            if (sr is not null)
            {
                if (!Undo(path, sr)) Restore(gameRoot, target, Stream, want);
                state.Sounds.Remove(Stream); save();
                sr = null;
            }
            if (streamed.Count > 0 && new FileInfo(path) is { Exists: true } f)
            {
                var put = new List<(string Name, byte[] Data)>();
                foreach (var n in streamed)
                {
                    var first = levels.Select(l => l.Names.GetValueOrDefault(n)).First(x => x is { IsStreamed: true })!;
                    if (Ready(n, first.Channels) is { } b) put.Add((n, b.Data));
                }
                long room = int.MaxValue - Align(f.Length, 256);
                long need = put.Sum(x => Align(x.Data.Length, 256)) + (256 << 10);
                if (need > room) { said.Add($"The new music and speech are {need / 1048576} MB together, and the game cannot read past 2 GB in its sound file: none of them went in"); put.Clear(); }
                if (put.Count > 0)
                {
                    NeedSpace(target, need);
                    sr = new SoundFileState { OrigLength = f.Length, OrigTicks = f.LastWriteTimeUtc.Ticks, Source = Stamp(gameRoot, Stream) };
                    state.Sounds[Stream] = sr; save();
                    var places = new Dictionary<string, long[]>();
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
                    {
                        long at = Align(f.Length, 256);
                        fs.SetLength(at);
                        foreach (var (n, data) in put)
                        {
                            fs.Position = at; fs.Write(data);
                            places[n] = [at, data.Length];
                            at = Align(at + data.Length, 256);
                        }
                        fs.SetLength(at + (256 << 10));         // (room after the last one, for a read that asks for more than there is)
                    }
                    f.Refresh();
                    (sr.Length, sr.Ticks, sr.Places, sr.Want) = (f.Length, f.LastWriteTimeUtc.Ticks, places, strWant);
                    save();
                    log?.Invoke($"  PC_Def.str: {put.Count} new sound(s), {(f.Length - sr.OrigLength) / 1048576.0:0.0} MB");
                }
            }
        }
        var placed = sr?.Places ?? [];

        // ── each level: its heads, and the ones kept in memory at the end of its .WAV ──
        int levelsDone = 0;
        foreach (var (headRel, wavRel, listed) in levels)
        {
            var names = listed;
            var mine = names.Keys.Where(wanted.ContainsKey).Order(StringComparer.Ordinal).ToList();
            string lw = mine.Count == 0 ? "" : Hash(mine.Select(n => $"{n}:{wanted[n].Hash}" + (names[n].IsStreamed ? ":" + (placed.TryGetValue(n, out var pl) ? pl[0] : -1) : "")));
            state.Sounds.TryGetValue(headRel, out var hr);
            state.Sounds.TryGetValue(wavRel, out var wr);
            bool inMemory = mine.Any(n => !names[n].IsStreamed);
            if ((hr?.Want ?? "") == lw && (!inMemory || wr?.Want == lw) && (inMemory || wr is null)) continue;

            string headPath = Path.Combine(target, headRel), wavPath = Path.Combine(target, wavRel);
            if (hr is not null) { if (!Undo(headPath, hr)) Restore(gameRoot, target, headRel, want); state.Sounds.Remove(headRel); }
            if (wr is not null) { if (!Undo(wavPath, wr)) Restore(gameRoot, target, wavRel, want); state.Sounds.Remove(wavRel); }
            if (hr is not null || wr is not null) save();
            if (mine.Count == 0) continue;

            var d = File.ReadAllBytes(headPath);
            names = ReadHeads(d);                               // (as it was: the heads have been put back)
            var memory = new List<(string Name, Fitted Sound)>();
            var heads = new List<(Named Named, uint Kind, long Place, Fitted Sound)>();
            foreach (var n in mine)
            {
                var x = names[n];
                if (x.IsStreamed)
                {
                    if (placed.TryGetValue(n, out var at) && Ready(n, x.Channels) is { } b && b.Data.Length == at[1]) heads.Add((x, Streamed | 1, at[0], b));
                    else said.Add($"{n}: not put in (it is not in the sound file as this level needs it)");
                    continue;
                }
                if (Ready(n, x.Channels) is not { } data) continue;
                if (data.Data.Length > MaxInMemory)
                {
                    said.Add($"{n} is {data.Data.Length / 1048576.0:0.0} MB as the game plays it, and a level keeps this sound in memory the whole time: at most {MaxInMemory >> 20} MB. Make it shorter, or mono");
                    continue;
                }
                memory.Add((n, data));
            }
            if (memory.Count == 0 && heads.Count == 0) continue;

            var wf = new FileInfo(wavPath);
            long wavAt = Align(wf.Length, 16);
            if (memory.Count > 0) NeedSpace(target, memory.Sum(m => Align(m.Sound.Data.Length, 16)));
            hr = new SoundFileState { OrigLength = d.Length, OrigTicks = File.GetLastWriteTimeUtc(headPath).Ticks, Source = Stamp(gameRoot, headRel) };
            var changing = memory.Select(m => names[m.Name]).Concat(heads.Select(h => h.Named));
            hr.OrigHeads = [.. changing.SelectMany(x => x.Heads).Select(at => $"{at}:{Convert.ToBase64String(d, at, 0x40)}")];
            state.Sounds[headRel] = hr;
            if (memory.Count > 0)
            {
                using var r = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var top = new byte[8];
                long size = r.Read(top) == 8 ? U(top, 4) : -1;
                wr = state.Sounds[wavRel] = new SoundFileState { OrigLength = wf.Length, OrigTicks = wf.LastWriteTimeUtc.Ticks, OrigSize = size, Source = Stamp(gameRoot, wavRel) };
            }
            save();

            if (memory.Count > 0)
            {
                using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                fs.SetLength(wavAt);
                foreach (var (n, sound) in memory)
                {
                    fs.Position = wavAt; fs.Write(sound.Data);
                    heads.Add((names[n], 1, wavAt, sound));
                    wavAt = Align(wavAt + sound.Data.Length, 16);
                }
                fs.SetLength(wavAt);
                fs.Position = 4; fs.Write(BitConverter.GetBytes((uint)fs.Length));     // (its head: the size it is read at)
            }
            using (var fs = new FileStream(headPath, FileMode.Open, FileAccess.Write, FileShare.Read))
                foreach (var (x, kind, place, sound) in heads)
                {
                    int channels = x.Channels, bytes = sound.Data.Length, frames = bytes / 2 / channels, rate = sound.Rate;
                    foreach (var at in x.Heads)
                    {
                        // ⚠ EVERY head of it: a spoken one has one for each language (0x400000: "in the player's language's file").
                        // Now they all say "in PC_Def.str": what is new is heard in every language.
                        var h = d.AsSpan(at, 0x40).ToArray();
                        void W(int i, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(i * 4), v);
                        W(2, kind); W(3, (uint)rate); W(4, 16); W(5, (uint)bytes); W(6, (uint)bytes); W(7, (uint)channels);
                        W(8, (uint)place); W(9, (uint)(frames * channels)); W(10, (uint)(channels * 2)); W(11, 0xcdcdcdcd); W(12, 0);
                        fs.Position = at; fs.Write(h);
                    }
                }
            foreach (var (rel, r) in new[] { (headRel, hr), (wavRel, wr) })
            {
                if (r is null || !state.Sounds.ContainsKey(rel)) continue;
                var fi = new FileInfo(Path.Combine(target, rel));
                (r.Length, r.Ticks, r.Want) = (fi.Length, fi.LastWriteTimeUtc.Ticks, lw);
            }
            save();
            levelsDone++;
            log?.Invoke($"  {headRel}: {heads.Count} new sound(s)");
        }
        if (levelsDone > 0) log?.Invoke($"  new sounds put into {levelsDone} level(s)");
        return said;
    }

    /// <summary>A new sound as it goes into the game: its bytes (16 bits) and its rate.</summary>
    sealed record Fitted(byte[] Data, int Rate);

    static byte[] PcmBytes(short[] s)
    {
        var b = new byte[s.Length * 2];
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan()).CopyTo(b);
        return b;
    }

    /// <summary>A file that could not be undone: the game's own again, or the one the mod brought.</summary>
    static void Restore(string gameRoot, string target, string rel, Composed want)
    {
        var dst = Path.Combine(target, rel);
        var src = Path.Combine(gameRoot, rel);
        if (File.Exists(src)) { File.Copy(src, dst, true); return; }
        if (want.Items.TryGetValue(new OverrideKey(rel, ModCompiler.WholeFile), out var o) && o.Bytes is { } b) { File.WriteAllBytes(dst, b); return; }
        throw new IOException($"{rel} could not be put back as it was");
    }

    static void NeedSpace(string dir, long need)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; } catch { return; }
        if (free < need + (100L << 20))
            throw new IOException($"The new sounds need {need / 1048576} MB on {Path.GetPathRoot(Path.GetFullPath(dir))}, and there are {free / 1048576} MB free.");
    }
}
