using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniNinjas.Mods;

/// <summary>Which entry inside which level archive a mod wants to change.</summary>
public readonly record struct OverrideKey(string Archive, string Entry)
{
    public override string ToString() => $"{Archive}!{Entry}";
}

/// <summary>A run of bytes written at a fixed offset inside an existing entry.</summary>
public readonly record struct Edit(int Offset, byte[] Data);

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
public sealed record Ovr(byte[]? Bytes, Edit[]? Edits, string FromMod)
{
    public Ovr(byte[] bytes, string fromMod) : this(bytes, null, fromMod) { }
    public Ovr(Edit[] edits, string fromMod) : this(null, edits, fromMod) { }

    public bool IsWholeContent => Bytes is not null;

    string? _h;
    /// <summary>Content hash, computed once. Tells "same change" from "different change".</summary>
    public string Hash
    {
        get
        {
            if (_h is not null) return _h;
            if (Bytes is not null) return _h = Convert.ToHexString(SHA256.HashData(Bytes), 0, 8);
            using var sha = SHA256.Create();
            foreach (var e in Edits!)
            {
                sha.TransformBlock(BitConverter.GetBytes(e.Offset), 0, 4, null, 0);
                sha.TransformBlock(e.Data, 0, e.Data.Length, null, 0);
            }
            sha.TransformFinalBlock([], 0, 0);
            return _h = Convert.ToHexString(sha.Hash!, 0, 8);
        }
    }

    /// <summary>Roughly what this costs to keep, for reporting.</summary>
    public int Weight => Bytes?.Length ?? Edits!.Sum(e => e.Data.Length + 8);

    /// <summary>Produce the finished entry from the pristine one.</summary>
    public byte[] Materialise(byte[] pristine)
    {
        if (Bytes is not null) return Bytes;
        var d = (byte[])pristine.Clone();
        foreach (var e in Edits!)
        {
            if (e.Offset < 0 || e.Offset + e.Data.Length > d.Length)
                throw new InvalidDataException(
                    $"edit at {e.Offset}+{e.Data.Length} falls outside a {d.Length}-byte entry — " +
                    "the cached mod was built against different pristine data");
            e.Data.CopyTo(d, e.Offset);
        }
        return d;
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
                         .Select(kv => kv.Key.Entry + ":" + kv.Value.Hash)
                         .OrderBy(s => s, StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts))), 0, 10);
    }
}

public static class Composer
{
    /// <summary>
    /// Merge the enabled mods in load order; later mods win an entry and the loss is recorded.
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
                if (c.Items.TryGetValue(k, out var prev) && prev.Hash != v.Hash)
                    c.Conflicts.Add(new Conflict(k, v.FromMod, prev.FromMod));
                c.Items[k] = v;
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
        foreach (var archive in want.Items.Keys.Select(k => k.Archive)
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
