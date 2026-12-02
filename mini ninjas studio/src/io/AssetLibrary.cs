using System.IO.Compression;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>One mesh found in the game's own files, as something that can be listed and drawn.</summary>
public sealed record AssetMesh(
    string Scene, string Archive, string File, int Vertex, int Index, int Verts, int Tris);

/// <summary>What one level archive contains.</summary>
public sealed record ArchiveInfo(
    string Scene, string Archive, int Prms, int Texs, int Meshes);

/// <summary>
/// An index of everything the imported game archives contain.
/// </summary>
/// <remarks>
/// ⚠ THIS IS A READ-ONLY CACHE, NOT PROJECT STATE. What the GAME contains is the same for every
/// project and expensive to build, so it is held outside <see cref="Domain.StudioProject"/> and
/// survives opening a different mod. The test applied throughout: if editing could change it, it
/// belongs to the project; if it cannot, it does not — which is what keeps "open another mod" from
/// dragging the last one's state along.
/// <para>
/// ⚠ BUILT ONCE AND KEPT. Opening fifty archives and classifying every chunk takes long enough to
/// be felt, and the answer cannot change unless the files do — so it is keyed by the archive's size
/// and write time, the same test the import itself uses to decide what to copy.
/// </para>
/// </remarks>
public sealed class AssetLibrary
{
    readonly string _assetsDir;
    readonly Dictionary<string, List<AssetMesh>> _meshes = new(StringComparer.OrdinalIgnoreCase);
    readonly List<ArchiveInfo> _archives = [];
    string _stamp = "";

    public AssetLibrary(string assetsDir) => _assetsDir = assetsDir;

    public IReadOnlyList<ArchiveInfo> Archives => _archives;

    /// <summary>Every archive under the imported assets, newest layout first.</summary>
    List<string> ArchivePaths()
    {
        var loc = Path.Combine(_assetsDir, "Scenes", "Locations");
        if (!Directory.Exists(loc)) return [];
        return [.. Directory.EnumerateFiles(loc, "*.zip", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A fingerprint of the imported set, so a rebuild is only done when it changed.</summary>
    string Stamp(List<string> paths)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var p in paths)
        {
            var fi = new FileInfo(p);
            sb.Append(p).Append(':').Append(fi.Length).Append(':')
              .Append(fi.LastWriteTimeUtc.Ticks).Append('|');
        }
        return sb.ToString();
    }

    /// <summary>Index the archives. Cheap when nothing has changed.</summary>
    public void Scan(Action<string>? report = null, bool force = false)
    {
        var paths = ArchivePaths();
        var stamp = Stamp(paths);
        if (!force && stamp == _stamp && _archives.Count > 0) return;

        _meshes.Clear();
        _archives.Clear();

        foreach (var path in paths)
        {
            var scene = Path.GetFileName(Path.GetDirectoryName(path)) ?? "?";
            var archive = Path.GetFileNameWithoutExtension(path);
            report?.Invoke($"{scene}/{archive}");
            int prms = 0, texs = 0, meshCount = 0;
            var found = new List<AssetMesh>();
            try
            {
                using var z = ZipFile.OpenRead(path);
                foreach (var e in z.Entries)
                {
                    var name = e.FullName;
                    if (name.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) { texs++; continue; }
                    if (!name.EndsWith(".prm", StringComparison.OrdinalIgnoreCase)) continue;
                    prms++;
                    try
                    {
                        using var s = e.Open();
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        var prm = PrmFile.Parse(ms.ToArray());
                        if (prm is null) continue;
                        foreach (var m in prm.Meshes())
                        {
                            int verts = prm.Chunks[m.Vertex].Count;
                            int tris = prm.Chunks[m.Index].Count / 3;
                            if (verts < 3 || tris < 1) continue;
                            found.Add(new AssetMesh(scene, archive, name, m.Vertex, m.Index, verts, tris));
                            meshCount++;
                        }
                    }
                    catch { /* one unreadable .prm must not lose the archive */ }
                }
            }
            catch { /* nor one unreadable archive the whole library */ }

            _archives.Add(new ArchiveInfo(scene, archive, prms, texs, meshCount));
            if (found.Count > 0) _meshes[$"{scene}/{archive}"] = found;
        }
        _stamp = stamp;
    }

    /// <summary>The meshes in one archive, largest first — the big ones are the interesting ones.</summary>
    public List<AssetMesh> Meshes(string scene, string archive) =>
        _meshes.TryGetValue($"{scene}/{archive}", out var l)
            ? [.. l.OrderByDescending(m => m.Tris)]
            : [];

    public int TotalMeshes => _meshes.Values.Sum(l => l.Count);

    /// <summary>
    /// One mesh's geometry, ready for the viewport.
    /// </summary>
    /// <remarks>
    /// Re-read from the archive rather than cached: the index is small and worth keeping, while
    /// every mesh's vertices would be hundreds of megabytes for a library nobody looks at all of.
    /// </remarks>
    public (List<(float X, float Y, float Z)> Verts, List<int> Tris)? Geometry(
        string scene, string archive, string file, int vertex, int index)
    {
        var path = Path.Combine(_assetsDir, "Scenes", "Locations", scene, archive + ".zip");
        if (!File.Exists(path)) return null;
        try
        {
            using var z = ZipFile.OpenRead(path);
            var e = z.GetEntry(file);
            if (e is null) return null;
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var prm = PrmFile.Parse(ms.ToArray());
            if (prm is null) return null;
            var verts = prm.Positions(vertex);
            var tris = prm.Indices(index);
            return verts.Count > 0 && tris.Count > 2 ? (verts, tris) : null;
        }
        catch { return null; }
    }
}
