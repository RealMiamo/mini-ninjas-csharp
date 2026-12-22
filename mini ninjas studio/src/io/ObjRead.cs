using System.Globalization;
using System.Numerics;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// A Wavefront .obj with its materials (the .mtl it names) and their pictures, as one model the way <see cref="FbxRead"/>
/// gives an FBX: so <see cref="HiroBody.OnePicture"/> puts every picture on it (the author 2026-12-22: "when i import the obj
/// shouldnt all the textures automaticly go onto it?" -- her I-Ninja has nine materials, its pictures in a Textures folder).
/// </summary>
/// <remarks>
/// A corner is one point per position, UV AND material (a point on the seam of two materials is two points), so a point
/// never has to show two pictures. Positions and UVs are as the file has them (UV origin bottom left).
/// </remarks>
static class ObjRead
{
    /// <param name="missing">Pictures the .mtl names that could not be found (or read).</param>
    public static FbxRead.Model Read(string path, out List<string> missing)
    {
        missing = [];
        var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var pos = new List<Vector3>(); var uvs = new List<Vector2>();
        var outPos = new List<float>(); var outUv = new List<float>(); var idx = new List<int>(); var triMat = new List<int>();
        var corner = new Dictionary<(int V, int T, int M), int>();
        var names = new List<string>(); var nameAt = new Dictionary<string, int>(StringComparer.Ordinal);
        var lib = new Dictionary<string, (Vector3 Kd, string? Map, string MtlDir)>(StringComparer.Ordinal);
        int cur = -1; bool anyUv = false;
        var face = new List<int>();
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int sp = line.IndexOfAny([' ', '\t']);
            string key = sp < 0 ? line : line[..sp], rest = sp < 0 ? "" : line[(sp + 1)..].Trim();
            var t = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            switch (key)
            {
                case "v" when t.Length >= 3: pos.Add(new(F(t[0]), F(t[1]), F(t[2]))); break;
                case "vt" when t.Length >= 1: uvs.Add(new(F(t[0]), t.Length > 1 ? F(t[1]) : 0)); break;
                case "mtllib": ReadMtl(dir, rest, lib); break;
                case "usemtl":
                    if (!nameAt.TryGetValue(rest, out cur)) { cur = names.Count; nameAt[rest] = cur; names.Add(rest); }
                    break;
                case "f" when t.Length >= 3:
                    face.Clear();
                    foreach (var c in t)
                    {
                        var p = c.Split('/');
                        if (!int.TryParse(p[0], out int vi)) continue;
                        vi = vi > 0 ? vi - 1 : pos.Count + vi;
                        int ti = -1;
                        if (p.Length > 1 && p[1].Length > 0 && int.TryParse(p[1], out ti)) ti = ti > 0 ? ti - 1 : uvs.Count + ti;
                        if (vi < 0 || vi >= pos.Count) continue;
                        if (ti >= uvs.Count) ti = -1;
                        if (!corner.TryGetValue((vi, ti, cur), out int at))
                        {
                            at = corner[(vi, ti, cur)] = outPos.Count / 3;
                            outPos.Add(pos[vi].X); outPos.Add(pos[vi].Y); outPos.Add(pos[vi].Z);
                            var uv = ti >= 0 ? uvs[ti] : Vector2.Zero;
                            outUv.Add(uv.X); outUv.Add(uv.Y);
                            if (ti >= 0) anyUv = true;
                        }
                        face.Add(at);
                    }
                    for (int k = 1; k + 1 < face.Count; k++) { idx.Add(face[0]); idx.Add(face[k]); idx.Add(face[k + 1]); triMat.Add(cur); }
                    break;
            }
        }
        // each material's picture (its map_Kd), found where the .mtl says or anywhere near the model
        var mats = new List<FbxRead.Material>();
        var read = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var (kd, map, mtlDir) = lib.TryGetValue(name, out var e) ? e : (new Vector3(0.8f), null, dir);
            byte[]? bytes = null;
            if (map is not null)
            {
                if (Find(dir, mtlDir, map) is { } file)
                {
                    if (!read.TryGetValue(file, out bytes)) { try { bytes = File.ReadAllBytes(file); } catch { bytes = null; } read[file] = bytes; }
                }
                if (bytes is null && !missing.Contains(map)) missing.Add(map);
            }
            mats.Add(new FbxRead.Material(name, bytes, map, kd));
        }
        return new FbxRead.Model { Pos = [.. outPos], Idx = [.. idx], Uv = anyUv ? [.. outUv] : null, TriMaterial = [.. triMat], Materials = mats };
    }

    static float F(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0;

    /// <summary>The materials of an .mtl: colour and picture each. A name with spaces in it is one file (Blender writes them so).</summary>
    static void ReadMtl(string dir, string rest, Dictionary<string, (Vector3 Kd, string? Map, string MtlDir)> lib)
    {
        var files = new List<string> { rest };
        if (!File.Exists(Path.Combine(dir, rest))) files = [.. rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];
        foreach (var f in files)
        {
            var file = Path.Combine(dir, f);
            if (!File.Exists(file)) file = Path.Combine(dir, Path.GetFileName(f));
            if (!File.Exists(file)) continue;
            string mtlDir = Path.GetDirectoryName(file) ?? dir, cur = "";
            Vector3 kd = new(0.8f); string? map = null, other = null;
            void Done() { if (cur.Length > 0) lib[cur] = (kd, map ?? other, mtlDir); }
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int sp = line.IndexOfAny([' ', '\t']);
                string key = sp < 0 ? line : line[..sp], arg = sp < 0 ? "" : line[(sp + 1)..].Trim();
                switch (key.ToLowerInvariant())
                {
                    case "newmtl": Done(); cur = arg; kd = new(0.8f); map = null; other = null; break;
                    case "kd":
                        var t = arg.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (t.Length >= 3) kd = new(F(t[0]), F(t[1]), F(t[2]));
                        break;
                    case "map_kd": map = MapFile(arg); break;
                    case "map_ka" or "map_d" or "map_basecolor": other ??= MapFile(arg); break;
                }
            }
            Done();
        }
    }

    /// <summary>A map line's file, after its options (-s 1 1 1, -bm 0.5, -clamp on...).</summary>
    static string MapFile(string arg)
    {
        var t = arg.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        int i = 0;
        while (i < t.Count && t[i].StartsWith('-') && t[i].Length > 1 && !float.TryParse(t[i], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            i++;
            while (i < t.Count && (float.TryParse(t[i], NumberStyles.Float, CultureInfo.InvariantCulture, out _) || t[i] is "on" or "off" || t[i].Length == 1)) i++;
        }
        return string.Join(' ', t.Skip(i)).Trim('"');
    }

    static readonly string[] Readable = [".png", ".jpg", ".jpeg", ".bmp", ".gif"];

    /// <summary>
    /// A picture the .mtl names: as written (beside the .mtl or the model), in a Textures folder, else any file of that name (or
    /// of that name as a PNG/JPG, for a .tga or .dds the studio can't read) in the model's folder and below.
    /// </summary>
    static string? Find(string dir, string mtlDir, string name)
    {
        name = name.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string leaf = Path.GetFileName(name), stem = Path.GetFileNameWithoutExtension(name);
        bool readable = Readable.Contains(Path.GetExtension(leaf).ToLowerInvariant());
        var tries = new List<string>();
        if (Path.IsPathRooted(name)) tries.Add(name);
        foreach (var d in new[] { mtlDir, dir })
        {
            tries.Add(Path.Combine(d, name));
            tries.Add(Path.Combine(d, leaf));
            tries.Add(Path.Combine(d, "Textures", leaf));
            tries.Add(Path.Combine(d, "textures", leaf));
        }
        if (readable) foreach (var p in tries) if (File.Exists(p)) return p;
        // anywhere below the model's folder (not too deep, not too many files)
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
            string? same = null, sameStem = null; int seen = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", opts))
            {
                if (++seen > 5000) break;
                var fn = Path.GetFileName(f);
                if (readable && same is null && string.Equals(fn, leaf, StringComparison.OrdinalIgnoreCase)) same = f;
                if (sameStem is null && string.Equals(Path.GetFileNameWithoutExtension(fn), stem, StringComparison.OrdinalIgnoreCase)
                    && Readable.Contains(Path.GetExtension(fn).ToLowerInvariant())) sameStem = f;
            }
            return same ?? sameStem;
        }
        catch { return null; }
    }
}
