using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniNinjas.Mods;

/// <summary>Which entry inside which level archive a mod wants to change.</summary>
public readonly record struct OverrideKey(string Archive, string Entry)
{
    public override string ToString() => Archive == SoundSwap.Archive ? $"the sound {Entry}" : $"{Archive}!{Entry}";
}

/// <summary>A run of bytes written at a fixed offset inside an existing entry.</summary>
/// <param name="In">In a .TEX: the ninja's own picture (<see cref="OwnItems.Picture"/>) the offset is in. Null: in the file.</param>
public readonly record struct Edit(int Offset, byte[] Data, string? In = null);

/// <summary>New contents for one of a .prm's chunks (the pieces it is made of), by its number.</summary>
public readonly record struct ChunkEdit(int Chunk, byte[] Data);

/// <summary>
/// What one mod wants that entry to contain — either the whole new contents, or a list of edits
/// to splice into the pristine ones.
/// <para>
/// ⚠ EDITS, NOT RESULTS, WHEREVER POSSIBLE. A reskin changes a few hundred KB of mip data inside a
/// 78 MB TEX blob. Caching the patched blob meant 1.8 GB for one mod and 29 GB for sixteen, and
/// reading it back cost more than the DXT encoding it was meant to save. Storing the edits makes
/// the same cache entry a few hundred KB, and lets the in-memory deliverer splice on demand instead
/// of materialising anything.
/// </para>
/// </summary>
/// <param name="Chunks">
/// For a .prm: the chunks that change. ⚠ This, not the whole new file, is what lets two mods reshape two things in
/// one level: the file came out patched by one of them alone, whichever was last.
/// </param>
public sealed record Ovr(byte[]? Bytes, Edit[]? Edits, string FromMod, ChunkEdit[]? Chunks = null)
{
    public Ovr(byte[] bytes, string fromMod) : this(bytes, null, fromMod) { }
    public Ovr(Edit[] edits, string fromMod) : this(null, edits, fromMod) { }
    public Ovr(ChunkEdit[] chunks, string fromMod) : this(null, null, fromMod, chunks) { }

    /// <summary>The things that have to be on their own in the level first (<see cref="OwnItems"/>): a bit each.</summary>
    public int Own { get; init; }

    public bool IsWholeContent => Bytes is not null && Edits is null && Chunks is null;

    string? _h;
    /// <summary>Content hash, computed once. Tells "same change" from "different change".</summary>
    public string Hash
    {
        get
        {
            if (_h is not null) return _h;
            if (Bytes is not null && Edits is null && Chunks is null && Own == 0) return _h = Convert.ToHexString(SHA256.HashData(Bytes), 0, 8);
            using var sha = SHA256.Create();
            if (Bytes is not null) sha.TransformBlock(Bytes, 0, Bytes.Length, null, 0);
            foreach (var e in Edits ?? [])
            {
                sha.TransformBlock(BitConverter.GetBytes(e.Offset), 0, 4, null, 0);
                sha.TransformBlock(e.Data, 0, e.Data.Length, null, 0);
                if (e.In is not null) { var key = Encoding.UTF8.GetBytes(e.In); sha.TransformBlock(key, 0, key.Length, null, 0); }
            }
            foreach (var c in Chunks ?? [])
            {
                sha.TransformBlock(BitConverter.GetBytes(~c.Chunk), 0, 4, null, 0);
                sha.TransformBlock(c.Data, 0, c.Data.Length, null, 0);
            }
            if (Own != 0) sha.TransformBlock(BitConverter.GetBytes((long)Own << 32 | (uint)OwnItems.VersionOf(Own)), 0, 8, null, 0);
            sha.TransformFinalBlock([], 0, 0);
            return _h = Convert.ToHexString(sha.Hash!, 0, 8);
        }
    }

    /// <summary>Roughly what this costs to keep, for reporting.</summary>
    public int Weight => (Bytes?.Length ?? 0) + (Edits?.Sum(e => e.Data.Length + 8) ?? 0) + (Chunks?.Sum(c => c.Data.Length + 8) ?? 0);

    /// <summary>Produce the finished entry from the pristine one.</summary>
    /// <param name="own">What is on its own in this level (<see cref="Own"/>): <paramref name="pristine"/> is already so.</param>
    public byte[] Materialise(byte[] pristine, OwnItems? own = null)
    {
        if (IsWholeContent) return Bytes!;
        var d = (byte[])(Bytes ?? pristine).Clone();
        foreach (var e in Edits ?? [])
        {
            int at = e.Offset + (e.In is null ? 0 : (own ?? throw new InvalidDataException($"\"{e.In}\" is not on its own in this level")).At(e.In));
            if (at < 0 || at + e.Data.Length > d.Length)
                throw new InvalidDataException(
                    $"edit at {at}+{e.Data.Length} falls outside a {d.Length}-byte entry — " +
                    "the cached mod was built against different pristine data");
            e.Data.CopyTo(d, at);
        }
        return Chunks is { Length: > 0 } ? PrmChunks.Apply(d, Chunks) : d;
    }

    /// <summary>
    /// This mod's changes to a file and, over them, another mod's. What they both change is the second one's;
    /// <paramref name="clash"/> says whether there was any such thing.
    /// </summary>
    public Ovr Then(Ovr next, out bool clash)
    {
        clash = false;
        if (next.Hash == Hash) return next;
        if (next.Bytes is not null) { clash = true; return next; }      // the whole file: nothing of ours is left
        var chunks = new SortedDictionary<int, byte[]>();
        foreach (var c in Chunks ?? []) chunks[c.Chunk] = c.Data;
        foreach (var c in next.Chunks ?? [])
        {
            if (chunks.TryGetValue(c.Chunk, out var had) && !had.AsSpan().SequenceEqual(c.Data)) clash = true;
            chunks[c.Chunk] = c.Data;
        }
        Edit[] edits = [.. Edits ?? [], .. next.Edits ?? []];
        // the same bytes twice? (both lists are written in order, so the second mod's stay on top)
        if (Edits is { Length: > 0 } && next.Edits is { Length: > 0 })
        {
            var all = Edits.GroupBy(e => e.In ?? "").ToDictionary(g => g.Key, g => g.OrderBy(e => e.Offset).ToArray());
            foreach (var e in next.Edits)
            {
                if (!all.TryGetValue(e.In ?? "", out var mine)) continue;
                int lo = 0, hi = mine.Length;
                while (lo < hi) { int mid = (lo + hi) / 2; if (mine[mid].Offset + mine[mid].Data.Length <= e.Offset) lo = mid + 1; else hi = mid; }
                if (lo < mine.Length && mine[lo].Offset < e.Offset + e.Data.Length) { clash = true; break; }
            }
        }
        return new Ovr(Bytes, edits.Length > 0 ? edits : null, next.FromMod,
                       chunks.Count > 0 ? [.. chunks.Select(c => new ChunkEdit(c.Key, c.Value))] : null) { Own = Own | next.Own };
    }
}

/// <summary>A .prm as the numbered chunks it is made of: which of them a mod changed, and putting the changes of several mods in.</summary>
public static class PrmChunks
{
    static (int Toc, int Count) Head(byte[] prm)
    {
        if (prm.Length < 16) return (0, -1);
        int toc = BitConverter.ToInt32(prm, 0), n = BitConverter.ToInt32(prm, 4);
        return toc < 16 || n < 0 || (long)toc + (long)n * 16 > prm.Length ? (0, -1) : (toc, n);
    }

    /// <summary>The chunks that differ, or null when the files are not the same .prm at all.</summary>
    public static ChunkEdit[]? Diff(byte[] pristine, byte[] patched)
    {
        var (t0, n) = Head(pristine); var (t1, m) = Head(patched);
        if (n < 0 || n != m) return null;
        var outp = new List<ChunkEdit>();
        for (int i = 0; i < n; i++)
        {
            var a = Body(pristine, t0, i); var b = Body(patched, t1, i);
            if (a.Length != b.Length || !a.SequenceEqual(b)) outp.Add(new ChunkEdit(i, b.ToArray()));
        }
        return [.. outp];
    }

    static ReadOnlySpan<byte> Body(byte[] prm, int toc, int i)
    {
        int o = BitConverter.ToInt32(prm, toc + i * 16), z = BitConverter.ToInt32(prm, toc + i * 16 + 4);
        return o < 0 || z <= 0 || (long)o + z > prm.Length ? [] : prm.AsSpan(o, z);
    }

    /// <summary>The .prm with those chunks in it: in place where they still fit, else at the end.</summary>
    public static byte[] Apply(byte[] prm, ChunkEdit[] edits)
    {
        var (toc, n) = Head(prm);
        if (n < 0) throw new InvalidDataException("not a .prm");
        var at = new Dictionary<int, int>();
        for (int i = 0; i < n; i++) { int o = BitConverter.ToInt32(prm, toc + i * 16); at[o] = at.GetValueOrDefault(o) + 1; }
        using var outp = new MemoryStream(prm.Length + edits.Sum(e => e.Data.Length + 16));
        outp.Write(prm);
        foreach (var (i, data) in edits)
        {
            if (i < 0 || i >= n) throw new InvalidDataException($"chunk {i} of {n}");
            int e = toc + i * 16, off = BitConverter.ToInt32(prm, e), size = BitConverter.ToInt32(prm, e + 4);
            if (data.Length == size && at[off] == 1) { outp.Position = off; outp.Write(data); outp.Position = outp.Length; continue; }
            outp.Position = outp.Length;
            while (outp.Length % 16 != 0) outp.WriteByte(0);
            int pos = (int)outp.Length;
            outp.Write(data);
            outp.Position = e;
            outp.Write(BitConverter.GetBytes(pos)); outp.Write(BitConverter.GetBytes(data.Length));
            outp.Position = outp.Length;
        }
        return outp.ToArray();
    }
}

/// <summary>
/// One mod, compiled: every archive entry it replaces. This is the expensive thing to produce
/// (DXT encoding, PRM patching) and the cheap thing to keep.
/// <para>
/// ⚠ THE WHOLE POINT OF THE REWRITE IS THIS SPLIT. The Python launcher re-derives every enabled
/// mod's output on every toggle, so turning one mod on costs the sum of all of them — 11 s each,
/// 2 minutes at ten mods. Compiling is cached per mod and composing is a dictionary merge, so
/// toggling costs what the ONE mod costs, and enabling ten costs ten cache hits.
/// </para>
/// </summary>
public sealed class ModOverrides
{
    public required string ModId { get; init; }
    public required Dictionary<OverrideKey, Ovr> Items { get; init; }
    public IEnumerable<string> Archives => Items.Keys.Select(k => k.Archive).Distinct();
}

/// <summary>Two enabled mods both replacing the same entry.</summary>
public sealed record Conflict(OverrideKey Key, string WinnerMod, string LosesMod);

/// <summary>The merged view of every enabled mod.</summary>
public sealed class Composed
{
    public Dictionary<OverrideKey, Ovr> Items { get; } = new();
    public List<Conflict> Conflicts { get; } = new();

    /// <summary>Per archive, the entry changes it needs.</summary>
    public Dictionary<string, Dictionary<string, Ovr>> ByArchive()
    {
        var m = new Dictionary<string, Dictionary<string, Ovr>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in Items)
        {
            if (!m.TryGetValue(k.Archive, out var d))
                m[k.Archive] = d = new Dictionary<string, Ovr>(StringComparer.Ordinal);
            d[k.Entry] = v;
        }
        return m;
    }

    /// <summary>A stable fingerprint of one archive's desired contents, for change detection.</summary>
    public string ArchiveFingerprint(string archive)
    {
        var parts = Items.Where(kv => string.Equals(kv.Key.Archive, archive, StringComparison.OrdinalIgnoreCase))
                         .Select(kv => kv.Key.Entry + ":" + kv.Value.Hash
                                       // (a model a mod changes is marked at the Launch: another mark, another file)
                                       + (kv.Value.Chunks is { Length: > 0 } ? $":m{LiveLooks.MarkVersion}" : ""))
                         .OrderBy(s => s, StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts))), 0, 10);
    }
}

public static class Composer
{
    /// <summary>
    /// Merge the enabled mods in load order. Two mods may change the same file (one level holds every texture and
    /// every model): what each changes in it goes in, and only what they BOTH change is the later one's (recorded).
    /// </summary>
    /// <remarks>
    /// This replaces the Python baker's pristine-MD5 check, which could only detect that another
    /// mod had already touched a level and then fall back to a full recompute. Here a collision is
    /// a named conflict the UI can show, and costs nothing.
    /// </remarks>
    public static Composed Compose(IEnumerable<ModOverrides> enabledInOrder)
    {
        var c = new Composed();
        foreach (var m in enabledInOrder)
            foreach (var (k, v) in m.Items)
            {
                if (!c.Items.TryGetValue(k, out var prev)) { c.Items[k] = v; continue; }
                c.Items[k] = prev.Then(v, out bool clash);
                if (clash) c.Conflicts.Add(new Conflict(k, v.FromMod, prev.FromMod));
            }
        return c;
    }
}

/// <summary>What is currently applied, so the next apply only touches what changed.</summary>
public sealed class DeliveryState
{
    public Dictionary<string, string> ArchiveFingerprints { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// For each archive we own, the SOURCE file's size and write time as of when we patched it.
    /// ⚠ This is what lets the mirror leave a patched archive alone without going blind: our copy
    /// differs from the source by design, so the source's own stamp is the only honest way to tell
    /// "still current" from "the game was updated under us".
    /// </summary>
    public Dictionary<string, string> SourceStamps { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files new sounds went into (<see cref="SoundSwap"/>), and how to undo that.</summary>
    public Dictionary<string, SoundFileState> Sounds { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public static DeliveryState Load(string path)
    {
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), StateJson.Default.DeliveryState) ?? new(); }
        catch { return new(); }
    }
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, StateJson.Default.DeliveryState));
    }
}

/// <summary>
/// ⚠ SOURCE-GENERATED, not reflection. This project is published trimmed, and the reflecting
/// JsonSerializer overloads warn (IL2026) because a trimmer cannot see which types they need: the
/// build succeeds and the save file silently fails to round-trip at runtime. Which would be the
/// worst possible place for it, since this file is how the launcher knows what is already applied.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(DeliveryState))]
internal partial class StateJson : JsonSerializerContext;

public sealed record ApplyPlan(List<string> Rewrite, List<string> Restore)
{
    public int Touches => Rewrite.Count + Restore.Count;
}

public interface IDeliverer
{
    /// <summary>What this delivery would touch, without doing it.</summary>
    ApplyPlan Plan(Composed want, DeliveryState state);
    /// <summary>Make the game see <paramref name="want"/>. Returns what it actually touched.</summary>
    ApplyPlan Apply(Composed want, DeliveryState state, Action<string>? log = null);
}

/// <summary>
/// Writes the archives to disk, the way the launcher works today — but differentially.
/// <para>
/// ⚠ This is the FALLBACK, and it is here first because it works with no injected code and no
/// unanswered questions. It cannot be instant: one logical change is ~22 physical archive rewrites,
/// because the engine compiles a shared asset into every level that uses it. What it does fix is
/// the part that scales with the number of mods — toggling one mod among ten rewrites only the
/// archives THAT mod affects, instead of re-baking all ten.
/// </para>
/// </summary>
public sealed class FileDeliverer(string pristineRoot, string targetRoot, Zip.Store store = Zip.Store.Deflate)
    : IDeliverer
{
    public ApplyPlan Plan(Composed want, DeliveryState state)
    {
        var rewrite = new List<string>();
        // (new sounds are no archive: SoundSwap puts them in)
        foreach (var archive in want.Items.Keys.Select(k => k.Archive).Where(a => a != SoundSwap.Archive)
                                   .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var fp = want.ArchiveFingerprint(archive);
            if (!state.ArchiveFingerprints.TryGetValue(archive, out var had) || had != fp)
                rewrite.Add(archive);
        }
        var wanted = want.Items.Keys.Select(k => k.Archive)
                         .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var restore = state.ArchiveFingerprints.Keys.Where(a => !wanted.Contains(a)).ToList();
        return new ApplyPlan(rewrite, restore);
    }

    public ApplyPlan Apply(Composed want, DeliveryState state, Action<string>? log = null)
    {
        var plan = Plan(want, state);
        var byArchive = want.ByArchive();

        // ⚠ TWO KINDS OF OVERRIDE. A texture or mesh change replaces an ENTRY INSIDE an archive, so
        // the archive is rebuilt. A custom level, a legacy mod's pre-patched zip, or
        // console_autoexec.txt replaces a WHOLE FILE, which is just a write — and must not be run
        // through the zip rewriter, which would try to parse a .wav or a .txt as an archive.
        bool IsWholeFile(string a) =>
            byArchive[a].Count == 1 && byArchive[a].ContainsKey(ModCompiler.WholeFile);

        var whole = plan.Rewrite.Where(IsWholeFile).ToList();
        var patch = plan.Rewrite.Where(a => !IsWholeFile(a)).ToList();

        foreach (var a in whole)
        {
            string dst = Path.Combine(targetRoot, a.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            var bytes = byArchive[a][ModCompiler.WholeFile].Bytes
                        ?? throw new InvalidDataException($"{a}: a whole-file override must carry contents");
            File.WriteAllBytes(dst, bytes);
            log?.Invoke($"  wrote {a} ({bytes.Length / 1024} KB)");
        }

        // ⚠ always rebuilt from the PRISTINE archive plus every override currently wanted for it,
        // never from whatever is already in the target. Patching a patched file is how the Python
        // path ended up needing an MD5 check to notice it had been handed the wrong baseline.
        Parallel.ForEach(patch, archive =>
        {
            string src = Path.Combine(pristineRoot, archive.Replace('/', Path.DirectorySeparatorChar));
            string dst = Path.Combine(targetRoot, archive.Replace('/', Path.DirectorySeparatorChar));
            string tmp = dst + ".part";
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            var sw = Stopwatch.StartNew();
            try
            {
                Zip.Rewrite(src, tmp, byArchive[archive], store);
                File.Move(tmp, dst, true);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                // ⚠ NAME THE FILE. Parallel.ForEach aggregates, so a bare
                // "Access to the path is denied" arrives N times with nothing to act on — which is
                // exactly how this surfaced: sixteen identical messages and no path in any of them.
                throw new IOException($"{archive}: {ex.Message}", ex);
            }
            log?.Invoke($"  rewrote {archive} ({byArchive[archive].Count} entr(y/ies), {sw.ElapsedMilliseconds} ms)");
        });

        Parallel.ForEach(plan.Restore, archive =>
        {
            string src = Path.Combine(pristineRoot, archive.Replace('/', Path.DirectorySeparatorChar));
            string dst = Path.Combine(targetRoot, archive.Replace('/', Path.DirectorySeparatorChar));
            // ⚠ a file the PRISTINE game never had (a custom level a mod shipped, or
            // console_autoexec.txt) cannot be restored — it has to go, or disabling the mod leaves
            // its level in the Play list forever. This is the orphan sweep the Python _sync_game
            // did by walking the whole tree; here it falls out of the delivery state for free.
            if (File.Exists(src)) { File.Copy(src, dst, true); log?.Invoke($"  restored {archive}"); }
            else if (File.Exists(dst)) { File.Delete(dst); log?.Invoke($"  removed {archive} (not in the base game)"); }
        });

        foreach (var a in plan.Restore) state.ArchiveFingerprints.Remove(a);
        foreach (var a in plan.Rewrite) state.ArchiveFingerprints[a] = want.ArchiveFingerprint(a);
        return plan;
    }
}
