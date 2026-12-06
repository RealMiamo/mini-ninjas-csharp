using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// One drawable part of a model: its triangles, its UVs (one per vertex), and its texture as PNG bytes.
/// <paramref name="Group"/> is what a TARGET picks by (a ninja's texture name, a prop's part).
/// </summary>
/// <param name="Alpha">Per vertex 0..1 for a pass the game BLENDS by its vertex alpha (snow over bark: TRANS_ON_OPAQUE), else null.</param>
public sealed record MeshPart(string Group, float[] Pos, int[] Idx, float[]? Uv, byte[]? Png, bool Cut, float[]? Alpha = null);

/// <summary>A named prop from the Python studio's entity catalogue (game assets/entities/&lt;id&gt;/).</summary>
public sealed record PyEntity(string Id, string Name, int Tris, string Dir, float[]? Basis);

/// <summary>A ninja (or one piece of gear) out of the Python studio's subjects.json.</summary>
public sealed record PySubject(string Key, string Label, string Glyph, string Hint, string[] Textures, bool IsNinja);

/// <summary>A replaceable target of a ninja: which parts of subjects.json it is, grouped Characters / Gear.</summary>
public sealed record PyTarget(string Key, string Subject, string Group, string Short, string Label, string Glyph,
                              int[] Parts, string Hint, string? Warn, string? FrameFrom = null);

/// <summary>
/// Reading what the PYTHON Mod Studio made: its subjects (the ninjas), its entity catalogue (named
/// props, each a mesh.obj + textures), and its project files (.mnstudio).
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "i also need to be able to import mod files from the python filetype" and "the
/// default browse option where the ninjas show up first".)
/// <para>
/// ⚠ COPIED IN, NOT READ IN PLACE: <see cref="ImportFrom"/> copies subjects.json and entities/ into the
/// C# studio's own game assets folder, so nothing here depends on the Python studio staying where it
/// is (or existing at all) after the import.
/// </para>
/// ⚠ .mnstudio = JSON {format:"mn-mod-studio", version:1, scene, scenes:[{name, code, doc:{terrain,
/// spawn, placed:[{asset, name, pos, matrix(9), box, size, prim, ...}], textures}}], modName, mod, ...}.
/// A placed prop's <c>pos</c> is the middle of its footprint at its lowest point -- the same pivot the
/// C# editor uses -- and <c>asset</c> is an entity id.
/// </remarks>
public static class PyStudio
{
    /// <summary>
    /// The Python studio's JSON, readable by .NET. ⚠ PYTHON WRITES NaN / Infinity as bare tokens
    /// (json.dump allows them; JSON does not), and System.Text.Json refuses the whole file -- every
    /// ninja failed to load because one vertex somewhere was NaN. They become null, which the readers
    /// below treat as a broken value (and the viewport drops broken vertices).
    /// </summary>
    public static string JsonText(string path) =>
        System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"(?<=[\[,:]\s*)-?(NaN|Infinity)(?=\s*[,\]\}])", "null");

    static double Num(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetDouble() : double.NaN;

    /// <summary>Why the last subject read failed (they answer null, so the reason is kept here).</summary>
    public static string LastError = "";

    /// <summary>The ninjas first, in the Python studio's order, then their gear.</summary>
    public static readonly PySubject[] Subjects =
    [
        new("hiro", "Hiro", "忍", "player character", ["Hiro", "Hat", "Pack"], true),
        new("master", "Ninja Master", "翁", "the old master", ["Master"], true),
        new("futo", "Futo", "太", "sumo ninja follower", ["Futo"], true),
        new("suzume", "Suzume", "雀", "ninja follower", ["Suzume"], true),
        new("tora", "Tora", "虎", "ninja follower", ["Tora"], true),
        new("kunoichi", "Kunoichi", "く", "ninja follower", ["Kunoichi"], true),
        new("shun", "Shun", "弓", "ninja follower", ["Shun"], true),
        new("sword", "Hiro's sword", "刀", "gear", ["Sword", "Holster"], false),
        new("hammer", "Futo's hammer", "槌", "gear", ["Hammer"], false),
        new("hammer2", "Tora's weapon", "槌", "gear", ["Hammer2"], false),
        new("blowpipe", "Suzume's blowpipe", "笛", "gear", ["Blowpipe"], false),
        new("spear", "Kunoichi's spear", "槍", "gear", ["KunoichiSpear", "KunoichiSpearHandle"], false),
        new("bow", "Shun's bow", "弓", "gear", ["ShunBow", "ShunBow2"], false),
    ];

    /// <summary>
    /// The Python studio's TARGETS, by part index into subjects.json's model.parts (the same 34-part
    /// list as its embedded MODEL): each ninja owns a few -- the whole character, the body alone, and
    /// each piece of gear. Ported from mod_studio.html's TARGETS/SUBJECTS tables, same order.
    /// </summary>
    public static readonly PyTarget[] Targets =
    [
        new("hiro", "hiro", "Characters", "Hiro (full)", "Hiro — full character", "忍", [0, 1, 2, 3, 4, 5, 6, 7, 8], "body + gear (no hat)", null),
        new("hirobody", "hiro", "Characters", "Hiro (body)", "Hiro — body only, no gear", "体", [0, 1, 2, 3, 8], "skin only (no gear)", null, FrameFrom: "hiro"),
        new("sword", "hiro", "Gear", "Sword", "Sword", "刀", [15], "Hiro's katana (chunk 307) — its own texture, no enemy-sword bleed", null),
        new("hat", "hiro", "Gear", "Hat", "Hat", "笠", [10, 11], "straw hat", null),
        new("pack", "hiro", "Gear", "Backpack", "Backpack", "荷", [4, 7], "bedroll + red back-rope (10489)", null),
        new("masterbody", "master", "Characters", "Ninja Master", "Ninja Master — full body", "翁", [16, 26, 27], "live-captured (3.7k v)", "captured from game — experimental"),
        new("masternohat", "master", "Characters", "Ninja Master (no hat)", "Ninja Master — body only, no hat", "翁", [16], "skin only (no hat)", "captured from game — experimental"),
        new("masterhat", "master", "Gear", "Master Hat", "Ninja Master — hat only", "笠", [26, 27], "user-identified via the live texture scan + part browser", null),
        new("futobody", "futo", "Characters", "Futo", "Futo — full body", "太", [17], "file-extracted (4.7k v)", "experimental"),
        new("hammer", "futo", "Gear", "Futo hammer", "Futo — hammer", "槌", [24, 25], "Club_Samurai mesh + texture (from files)", null),
        new("suzumebody", "suzume", "Characters", "Suzume", "Suzume — full body", "雀", [18], "file-extracted", "experimental"),
        new("suzumeweapon", "suzume", "Gear", "Suzume flute", "Suzume — flute", "笛", [28], "user-confirmed (vchunk 409)", null),
        new("suzumeheadband", "suzume", "Gear", "Suzume headband", "Suzume — headband", "鉢", [29], "user-confirmed (vchunk 4235)", null),
        new("torabody", "tora", "Characters", "Tora", "Tora — full body", "虎", [19, 22], "file-extracted", "experimental"),
        new("toraweapon", "tora", "Gear", "Tora blades", "Tora — twin blades", "刃", [22], "split out of his body mesh (the game bakes them in)", null),
        new("kunoichibody", "kunoichi", "Characters", "Kunoichi", "Kunoichi — full body", "く", [20], "file-extracted", "experimental"),
        new("kunoichispear", "kunoichi", "Gear", "Kunoichi spear", "Kunoichi — spear (blade + handle)", "槍", [30, 31], "live GPU capture (vchunk 137, C02) — a model import replaces the whole weapon", null),
        new("shunbody", "shun", "Characters", "Shun", "Shun — full body", "弓", [21, 23], "file-extracted", "experimental"),
        new("shunweapon", "shun", "Gear", "Shun quiver", "Shun — quiver + arrows", "矢", [23], "his own chunk (5004)", null),
        new("shunbow", "shun", "Gear", "Shun bow", "Shun — bow (2 pieces)", "弓", [32, 33], "live GPU capture (vchunks 344+350, C02) — skinned to his hand", null),
    ];

    /// <summary>A subject's targets, in order (its first is the one it opens on).</summary>
    public static IEnumerable<PyTarget> TargetsOf(string subject) => Targets.Where(t => t.Subject == subject);

    // ── finding the Python studio ───────────────────────────────────────────────────────────

    static bool HasAssets(string dir) =>
        Directory.Exists(Path.Combine(dir, "game assets", "entities")) || File.Exists(Path.Combine(dir, "game assets", "subjects.json"));

    /// <summary>The Python studio's folder: the one given, else the usual places near this studio.</summary>
    public static string? FindFolder(string? configured, string appDir)
    {
        var cands = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) cands.Add(configured!);
        try
        {
            // this repository's layout: apps/csharp/<studio> and apps/python/mini ninjas model viewer/dev
            var apps = Path.GetFullPath(Path.Combine(appDir, "..", ".."));
            cands.Add(Path.Combine(apps, "python", "mini ninjas model viewer", "dev"));
            cands.Add(Path.Combine(apps, "python", "mini ninjas model viewer", "dev", "mini ninjas model viewer"));
            // a released Python studio unpacked beside this one
            var parent = Path.GetDirectoryName(appDir.TrimEnd(Path.DirectorySeparatorChar));
            if (parent is not null)
                foreach (var d in Directory.EnumerateDirectories(parent, "Mini Ninjas Mod Studio*"))
                    cands.Add(d);
        }
        catch { }
        // LAST: this studio's own folder. After a Python user updates in place, the C# exe stands
        // where the Python one did, beside its game assets, entity catalogue and mods/ -- that folder
        // IS the Python studio's.
        cands.Add(appDir);
        return cands.FirstOrDefault(c => { try { return HasAssets(c); } catch { return false; } });
    }

    /// <summary>The Python studio's projects: its mods folder.</summary>
    public static string? ProjectsDir(string? pyFolder) =>
        pyFolder is not null && Directory.Exists(Path.Combine(pyFolder, "mods")) ? Path.Combine(pyFolder, "mods") : null;

    /// <summary>A prop's picture, if there is one.</summary>
    public static string? ThumbPath(string assetsDir, string id) =>
        Path.Combine(assetsDir, "thumbs", id + ".png") is var p && File.Exists(p) ? p : null;

    // ── the catalogue ───────────────────────────────────────────────────────────────────────

    public static List<PyEntity> Entities(string assetsDir)
    {
        var list = new List<PyEntity>();
        var root = Path.Combine(assetsDir, "entities");
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                var aj = Path.Combine(dir, "asset.json");
                if (!File.Exists(aj) || !File.Exists(Path.Combine(dir, "mesh.obj"))) continue;
                var o = JsonNode.Parse(JsonText(aj)) as JsonObject;
                if (o is null) continue;
                // the asset's facing IN THE WORLD where it ships (its own matrix with its ancestors'
                // folded in): row-major 3x3 for column vectors (world = B·v). ⚠ `world_basis`, as the
                // Python editor draws with (asset_world_basis) -- `basis` is the entity's OWN matrix,
                // which differs (the barrel's swaps X and Z), so props were drawn turned unlike the game
                var bn = o["world_basis"] is JsonArray { Count: 9 } ? o["world_basis"] : o["basis"];
                float[]? basis = bn is JsonArray b && b.Count == 9 ? [.. b.Select(x => (float)N(x))] : null;
                list.Add(new PyEntity(Path.GetFileName(dir), o["name"]?.ToString() ?? Path.GetFileName(dir), o["tris"]?.GetValue<int>() ?? 0, dir, basis));
            }
            catch { /* one bad entity must not lose the catalogue */ }
        }
        return [.. list.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A Wavefront .obj as flat positions + triangle indices (polygons fanned).</summary>
    public static (float[] Positions, int[] Indices)? Obj(string path)
    {
        try
        {
            var pos = new List<float>();
            var idx = new List<int>();
            var ci = CultureInfo.InvariantCulture;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.StartsWith("v "))
                {
                    var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 4) continue;
                    pos.Add(float.Parse(p[1], ci)); pos.Add(float.Parse(p[2], ci)); pos.Add(float.Parse(p[3], ci));
                }
                else if (line.StartsWith("f "))
                {
                    var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    int n = pos.Count / 3;
                    var face = new List<int>();
                    for (int i = 1; i < p.Length; i++)
                    {
                        var s = p[i].Split('/')[0];
                        if (!int.TryParse(s, NumberStyles.Integer, ci, out int v)) continue;
                        face.Add(v < 0 ? n + v : v - 1);            // 1-based, or relative when negative
                    }
                    for (int i = 1; i + 1 < face.Count; i++) { idx.Add(face[0]); idx.Add(face[i]); idx.Add(face[i + 1]); }
                }
            }
            return pos.Count >= 9 && idx.Count >= 3 ? (pos.ToArray(), idx.ToArray()) : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// A prop's parts with textures: mesh.obj's <c>g partN</c> groups (vertex + UV indices unrolled per
    /// corner), each with asset.json's parts[N].texture and its cut-out flag.
    /// </summary>
    /// <remarks>⚠ NO V FLIP: mesh.obj carries the game's raw UVs, sampled top-down (the Python studio's note).</remarks>
    public static List<MeshPart>? EntityParts(string dir)
    {
        try
        {
            var meta = new Dictionary<int, (string? Tex, bool Cut)>();
            var helper = new HashSet<int>();
            // the vertex alpha of its blended passes (Catalogue.VertexAlpha), by part index
            var valpha = new Dictionary<int, byte[]>();
            try
            {
                var vf = Path.Combine(dir, Catalogue.VertexAlphaFile);
                if (File.Exists(vf) && JsonNode.Parse(File.ReadAllText(vf)) is JsonObject vo)
                    foreach (var (k, val) in vo)
                        if (int.TryParse(k, out int vk) && val?.ToString() is { Length: > 0 } b64) valpha[vk] = Convert.FromBase64String(b64);
            }
            catch { }
            var aj = Path.Combine(dir, "asset.json");
            if (File.Exists(aj) && JsonNode.Parse(JsonText(aj)) is JsonObject a && a["parts"] is JsonArray ps)
                foreach (var n in ps)
                    if (n is JsonObject o)
                    {
                        int pi = o["index"]?.GetValue<int>() ?? meta.Count;
                        meta[pi] = (o["texture"]?.ToString(), o["transparent"]?.GetValue<bool>() == true);
                        if ((o["material_name"]?.ToString() ?? "").StartsWith("_Glacier/", StringComparison.Ordinal)) helper.Add(pi);
                    }
            var ci = CultureInfo.InvariantCulture;
            var v = new List<float>(); var vt = new List<float>();
            var parts = new List<(string Name, List<float> P, List<float> U, List<int> I)>();
            var bases = new List<int>(); var alphas = new List<List<float>?>();
            int cur = -1;
            foreach (var raw in File.ReadLines(Path.Combine(dir, "mesh.obj")))
            {
                var line = raw.Trim();
                if (line.StartsWith("v ")) { var q = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); v.Add(F(q[1])); v.Add(F(q[2])); v.Add(F(q[3])); }
                else if (line.StartsWith("vt ")) { var q = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); vt.Add(F(q[1])); vt.Add(q.Length > 2 ? F(q[2]) : 0); }
                else if (line.StartsWith("g "))
                {
                    var gname = line[2..].Trim();
                    parts.Add((gname, new List<float>(), new List<float>(), new List<int>())); cur = parts.Count - 1;
                    bases.Add(v.Count / 3);
                    int gi = gname.StartsWith("part") && int.TryParse(gname[4..], out int gn) ? gn : cur;
                    alphas.Add(valpha.ContainsKey(gi) ? new List<float>() : null);
                }
                else if (line.StartsWith("f "))
                {
                    if (cur < 0) { parts.Add(("part0", new List<float>(), new List<float>(), new List<int>())); cur = 0; bases.Add(0); alphas.Add(null); }
                    var (_, P, U, I) = parts[cur];
                    var q = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var corner = new List<int>();
                    for (int k = 1; k < q.Length; k++)
                    {
                        var f = q[k].Split('/');
                        if (!int.TryParse(f[0], NumberStyles.Integer, ci, out int vi)) continue;
                        vi = vi < 0 ? v.Count / 3 + vi : vi - 1;
                        int ti = f.Length > 1 && int.TryParse(f[1], NumberStyles.Integer, ci, out int t) ? (t < 0 ? vt.Count / 2 + t : t - 1) : -1;
                        if ((uint)vi >= v.Count / 3) continue;
                        P.Add(v[vi * 3]); P.Add(v[vi * 3 + 1]); P.Add(v[vi * 3 + 2]);
                        if ((uint)ti < vt.Count / 2) { U.Add(vt[ti * 2]); U.Add(vt[ti * 2 + 1]); } else { U.Add(0); U.Add(0); }
                        if (alphas[cur] is { } al)
                        {
                            int gi = parts[cur].Name.StartsWith("part") && int.TryParse(parts[cur].Name[4..], out int gn2) ? gn2 : cur;
                            var src = valpha[gi]; int lv = vi - bases[cur];
                            al.Add((uint)lv < src.Length ? src[lv] / 255f : 1f);
                        }
                        corner.Add(P.Count / 3 - 1);
                    }
                    for (int k = 1; k + 1 < corner.Count; k++) { I.Add(corner[0]); I.Add(corner[k]); I.Add(corner[k + 1]); }
                }
            }
            // ⚠ the engine's _Glacier/ helper passes (Coverbox = where a ninja hides, InsideBound, the
            // collision meshes) are in the asset but the game never draws them: a pine tree showed its
            // Coverbox as a white box (the author 2026-12-04: "remove the white parts … thats not on the acually
            // model"). Left out of the editor's model -- unless the asset IS only helpers (an invisible
            // wall from the All tab), which is then drawn so it can be seen and placed.
            int Idx(int i) => parts[i].Name.StartsWith("part") && int.TryParse(parts[i].Name[4..], out int n) ? n : i;
            bool allHelpers = Enumerable.Range(0, parts.Count).Where(i => parts[i].I.Count >= 3).All(i => helper.Contains(Idx(i)));
            var list = new List<MeshPart>();
            for (int i = 0; i < parts.Count; i++)
            {
                var (name, P, U, I) = parts[i];
                if (I.Count < 3) continue;
                int idx = Idx(i);
                if (!allHelpers && helper.Contains(idx)) continue;
                meta.TryGetValue(idx, out var m);
                byte[]? png = m.Tex is { Length: > 0 } tf && File.Exists(Path.Combine(dir, tf)) ? File.ReadAllBytes(Path.Combine(dir, tf)) : null;
                list.Add(new MeshPart(name, [.. P], [.. I], [.. U], png, m.Cut, alphas[i] is { } pa && pa.Count == P.Count / 3 ? [.. pa] : null));
            }
            return list.Count > 0 ? list : null;
        }
        catch (Exception e) { LastError = e.Message; return null; }

        static float F(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : float.NaN;
    }

    /// <summary>A part with what skinning needs: per vertex 4 palette slots and 4 weights, and which palette ("body"/"upper"; "" = rigid).</summary>
    public sealed record SkinPart(MeshPart Mesh, int[] Slots, float[] Weights, string Palette);

    /// <summary>
    /// A target's parts WITH their skin (subjects.json bones/wts/pal) for the Animation tab. A vertex
    /// whose weights hold a NaN belongs to a rigid part and rides its first slot alone (see below).
    /// </summary>
    public static List<SkinPart>? SkinParts(string assetsDir, PyTarget t)
    {
        var meshes = TargetParts(assetsDir, t);
        if (meshes is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(JsonText(Path.Combine(assetsDir, "subjects.json")));
            var all = doc.RootElement.GetProperty("model").GetProperty("parts").EnumerateArray().ToList();
            var outl = new List<SkinPart>();
            int k = 0;
            foreach (int i in t.Parts.OrderBy(x => x))
            {
                if (k >= meshes.Count) break;
                var part = all[i];
                var mesh = meshes[k++];
                int nv = mesh.Pos.Length / 3;
                var slots = new int[nv * 4]; var w = new float[nv * 4];
                string pal = part.TryGetProperty("pal", out var pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() ?? "" : "";
                bool skinned = (pal == "body" || pal == "upper") && part.TryGetProperty("bones", out var bs) && bs.ValueKind == JsonValueKind.Array && part.TryGetProperty("wts", out var ws) && ws.ValueKind == JsonValueKind.Array;
                if (skinned)
                {
                    var bl = part.GetProperty("bones").EnumerateArray().ToList(); var wl = part.GetProperty("wts").EnumerateArray().ToList();
                    for (int v = 0; v < nv && v < bl.Count && v < wl.Count; v++)
                    {
                        var bb = bl[v].EnumerateArray().ToList(); var ww = wl[v].EnumerateArray().ToList();
                        // ⚠ RIGID parts (Hiro's sword pieces, a pack piece, a head piece) come out of the export
                        // as bones [s,0,0,0] + weights [0, NaN, ~0.9, 0] -- a misread format, not weights.
                        // Dropping the NaN put the weight on slot 0 (the HIPS), so the sword floated off his
                        // back. They ride their FIRST slot (the sword -> bone 20, the back; checked 2026-12-02).
                        if (ww.Any(x => x.ValueKind != JsonValueKind.Number || !double.IsFinite(x.GetDouble())) && bb.Count > 0 && bb[0].ValueKind == JsonValueKind.Number)
                        {
                            slots[v * 4] = (int)bb[0].GetDouble(); w[v * 4] = 1;
                            continue;
                        }
                        float sum = 0;
                        for (int j = 0; j < 4 && j < bb.Count && j < ww.Count; j++)
                        {
                            double x = ww[j].ValueKind == JsonValueKind.Number ? ww[j].GetDouble() : double.NaN;
                            slots[v * 4 + j] = bb[j].ValueKind == JsonValueKind.Number ? (int)bb[j].GetDouble() : 0;
                            w[v * 4 + j] = double.IsFinite(x) && x > 0 ? (float)x : 0;
                            sum += w[v * 4 + j];
                        }
                        if (sum > 1e-6f) for (int j = 0; j < 4; j++) w[v * 4 + j] /= sum;
                        else { w[v * 4] = 1; }
                    }
                }
                outl.Add(new SkinPart(mesh, slots, w, skinned ? pal : ""));
            }
            return outl;
        }
        catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; return null; }
    }

    /// <summary>A subject's parts with textures (subjects.json: per-part uvs, textures as PNG data URIs).</summary>
    public static List<MeshPart>? SubjectParts(string assetsDir, PySubject s) =>
        ReadParts(assetsDir, (i, tex, part) => s.Textures.Contains(tex) && Wanted(s, tex, part));

    /// <summary>A target's parts (by index into model.parts), textured; the group is the texture slot.</summary>
    public static List<MeshPart>? TargetParts(string assetsDir, PyTarget t) =>
        ReadParts(assetsDir, (i, tex, part) => t.Parts.Contains(i));

    /// <summary>The parts of subjects.json that <paramref name="keep"/> takes (index, texture, part).</summary>
    static List<MeshPart>? ReadParts(string assetsDir, Func<int, string, JsonElement, bool> keep)
    {
        try
        {
            var path = Path.Combine(assetsDir, "subjects.json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(JsonText(path));
            var root = doc.RootElement;
            var texPng = new Dictionary<string, byte[]?>();
            byte[]? Tex(string name)
            {
                if (texPng.TryGetValue(name, out var b)) return b;
                b = null;
                if (root.TryGetProperty("textures", out var ts) && ts.TryGetProperty(name, out var t) && t.GetString() is { } uri)
                {
                    int comma = uri.IndexOf(',');
                    try { b = Convert.FromBase64String(comma >= 0 ? uri[(comma + 1)..] : uri); } catch { b = null; }
                }
                return texPng[name] = b;
            }
            var list = new List<MeshPart>();
            int index = -1;
            foreach (var part in root.GetProperty("model").GetProperty("parts").EnumerateArray())
            {
                index++;
                var tex = part.TryGetProperty("tex", out var tt) ? tt.GetString() : null;
                if (tex is null || !keep(index, tex, part)) continue;
                var pos = new List<float>();
                foreach (var vv in part.GetProperty("verts").EnumerateArray()) { var a = vv.EnumerateArray().ToArray(); pos.Add((float)Num(a[0])); pos.Add((float)Num(a[1])); pos.Add((float)Num(a[2])); }
                var uv = new List<float>();
                if (part.TryGetProperty("uvs", out var us))
                    foreach (var u in us.EnumerateArray()) { var a = u.EnumerateArray().ToArray(); uv.Add((float)Num(a[0])); uv.Add((float)Num(a[1])); }
                var idx = new List<int>();
                foreach (var tr in part.GetProperty("tris").EnumerateArray())
                {
                    if (tr.ValueKind == JsonValueKind.Array) foreach (var i in tr.EnumerateArray()) idx.Add(i.GetInt32());
                    else idx.Add(tr.GetInt32());
                }
                list.Add(new MeshPart(tex, [.. pos], [.. idx], uv.Count == pos.Count / 3 * 2 ? [.. uv] : null, Tex(tex), false));
            }
            return list.Count > 0 ? list : null;
        }
        catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; return null; }
    }

    /// <summary>Which of a subject's parts are drawn (Hiro's and the Master's duplicate heads, hung-up packs).</summary>
    static bool Wanted(PySubject s, string tex, JsonElement part)
    {
        int Get(string k) => part.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : 0;
        if (s.Key == "hiro" && tex == "Hiro" && Get("hat") == 1) return false;
        if (s.Key == "master" && Get("hat") == 1) return false;
        if (s.Key == "hiro" && tex == "Pack" && Get("static") == 1) return false;
        return true;
    }

    /// <summary>One subject's geometry: every part of subjects.json whose texture is one of its own.</summary>
    public static (float[] Positions, int[] Indices)? Subject(string assetsDir, PySubject s)
    {
        try
        {
            var path = Path.Combine(assetsDir, "subjects.json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(JsonText(path));
            var pos = new List<float>(); var idx = new List<int>();
            foreach (var part in doc.RootElement.GetProperty("model").GetProperty("parts").EnumerateArray())
            {
                var tex = part.TryGetProperty("tex", out var t) ? t.GetString() : null;
                if (tex is null || !s.Textures.Contains(tex)) continue;
                // ⚠ Hiro's head comes twice (with and without the hat): the hatless one, plus the Hat
                if (s.Key == "hiro" && tex == "Hiro" && part.TryGetProperty("hat", out var h) && h.ValueKind == JsonValueKind.Number && h.GetInt32() == 1) continue;
                // ⚠ the Master's second body is the one wearing a hat: the plain one only
                if (s.Key == "master" && part.TryGetProperty("hat", out var mh) && mh.ValueKind == JsonValueKind.Number && mh.GetInt32() == 1) continue;
                // the pack's static copies are the ones hung on a hook, not on his back
                if (s.Key == "hiro" && tex == "Pack" && part.TryGetProperty("static", out var st) && st.ValueKind == JsonValueKind.Number && st.GetInt32() == 1) continue;
                int baseV = pos.Count / 3;
                foreach (var v in part.GetProperty("verts").EnumerateArray())
                {
                    var a = v.EnumerateArray().ToArray();
                    pos.Add((float)Num(a[0])); pos.Add((float)Num(a[1])); pos.Add((float)Num(a[2]));
                }
                // tris: flat [a,b,c,...] or [[a,b,c],...]
                foreach (var tr in part.GetProperty("tris").EnumerateArray())
                {
                    if (tr.ValueKind == JsonValueKind.Array) foreach (var i in tr.EnumerateArray()) idx.Add(baseV + i.GetInt32());
                    else idx.Add(baseV + tr.GetInt32());
                }
            }
            if (pos.Count < 9 || idx.Count < 3) { LastError = $"no parts with the textures {string.Join(", ", s.Textures)}"; return null; }
            return (pos.ToArray(), idx.ToArray());
        }
        catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; return null; }
    }

    public static bool HasSubjects(string assetsDir) => File.Exists(Path.Combine(assetsDir, "subjects.json"));

    // ── .mnstudio projects ──────────────────────────────────────────────────────────────────

    /// <summary>One scene of a .mnstudio project, as the C# editor needs it.</summary>
    public sealed record PyScene(string Name, string Code, List<PyPlaced> Placed, JsonObject? Terrain, JsonObject? Spawn);

    public sealed record PyPlaced(string Asset, string Name, float X, float Y, float Z, float[] Matrix);

    /// <summary>Read every scene of a .mnstudio project file.</summary>
    public static List<PyScene> ReadProject(string file, out string error)
    {
        error = "";
        var scenes = new List<PyScene>();
        try
        {
            if (JsonNode.Parse(JsonText(file)) is not JsonObject o) { error = "not a JSON file"; return scenes; }
            if (o["format"]?.ToString() is { } f && f != "mn-mod-studio") { error = $"not a Mod Studio project (format '{f}')"; return scenes; }
            var list = o["scenes"] as JsonArray;
            IEnumerable<JsonNode?> src = list is { Count: > 0 } ? list : (o["scene"] is JsonObject one ? [one] : []);
            foreach (var n in src)
            {
                if (n is not JsonObject sc || sc["doc"] is not JsonObject doc) continue;
                var placed = new List<PyPlaced>();
                foreach (var p in doc["placed"] as JsonArray ?? [])
                {
                    if (p is not JsonObject j || j["pos"] is not JsonArray pa || pa.Count < 3) continue;
                    var m = j["matrix"] is JsonArray ma && ma.Count == 9 ? ma.Select(x => (float)(x?.GetValue<double>() ?? 0)).ToArray() : [1, 0, 0, 0, 1, 0, 0, 0, 1];
                    placed.Add(new PyPlaced(j["asset"]?.ToString() ?? "", j["name"]?.ToString() ?? "prop",
                        (float)pa[0]!.GetValue<double>(), (float)pa[1]!.GetValue<double>(), (float)pa[2]!.GetValue<double>(), m));
                }
                scenes.Add(new PyScene(sc["name"]?.ToString() ?? "scene", sc["code"]?.ToString() ?? "",
                    placed, doc["terrain"]?.DeepClone() as JsonObject, doc["spawn"]?.DeepClone() as JsonObject));
            }
            if (scenes.Count == 0) error = "no scenes in that project";
        }
        catch (Exception e) { error = e.Message; }
        return scenes;
    }

    /// <summary>
    /// A Python terrain block as a mesh: (cells+1)² heights over w × d, from its corner <c>pos</c>.
    /// </summary>
    /// <summary>A JSON number as a double whatever it holds (a value built in memory keeps its C# type).</summary>
    public static double N(JsonNode? n, double fallback = 0) =>
        n is JsonValue v ? (v.TryGetValue<double>(out var d) ? d : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<float>(out var f) ? f : fallback) : fallback;

    /// <summary>
    /// The terrain's grid: (cells+1)² corners, x/z from its bounds, y = pos.y + height.
    /// ⚠ <c>pos</c> is the terrain's CENTRE (Python: corner = pos + size.min, size ±w/2 × ±d/2), not a
    /// corner -- read as a corner, the C01 farm level's house stood half off its ground.
    /// ⚠ A terrain never sculpted has no heights: it is flat at its slab's TOP, pos.y + h (the
    /// spawn stands on 2105.1 + 40), which is also what the Python brush fills a new grid with.
    /// </summary>
    public static (int Cells, float X0, float Z0, float W, float D, float Y, float[] H) Grid(JsonObject t)
    {
        int cells = (int)N(t["cells"], 32);
        float w = (float)N(t["w"], 5000), d = (float)N(t["d"], 5000), h = (float)N(t["h"], 0);
        var p = t["pos"] as JsonArray;
        float cx = (float)N(p?[0]), cy = (float)N(p?[1]), cz = (float)N(p?[2]);
        int side = cells + 1;
        var hs = (t["heights"] as JsonArray)?.Select(x => (float)N(x)).ToArray();
        if (hs is null || hs.Length != side * side) { if (cells < 1) cells = 32; side = cells + 1; hs = Enumerable.Repeat(h, side * side).ToArray(); }
        return (cells, cx - w / 2, cz - d / 2, w, d, cy, hs);
    }

    /// <summary>The terrain surface's height at (x, z), bilinear between its corners, or null off it.</summary>
    public static float? HeightAt(JsonObject t, float x, float z)
    {
        var (cells, x0, z0, w, d, y0, hs) = Grid(t);
        float fx = (x - x0) / w * cells, fz = (z - z0) / d * cells;
        if (fx < 0 || fz < 0 || fx > cells || fz > cells) return null;
        int ix = Math.Min((int)fx, cells - 1), iz = Math.Min((int)fz, cells - 1), side = cells + 1;
        float tx = fx - ix, tz = fz - iz;
        float a = hs[iz * side + ix], b = hs[iz * side + ix + 1], c = hs[(iz + 1) * side + ix], e = hs[(iz + 1) * side + ix + 1];
        // the surface as it is DRAWN (and built): two flat triangles a cell, split b-c -- not a
        // bilinear blend, which rides up to ~half a cell's slope off it and buried what sat on it
        return y0 + (tx + tz <= 1 ? a + (b - a) * tx + (c - a) * tz : e + (c - e) * (1 - tx) + (b - e) * (1 - tz));
    }

    public static (float[] Positions, int[] Indices)? Terrain(JsonObject t)
    {
        try
        {
            var (cells, x0, z0, w, d, y0, hs) = Grid(t);
            int n = cells + 1;
            var pos = new float[n * n * 3];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int k = j * n + i;
                    pos[k * 3] = x0 + i * w / cells;
                    pos[k * 3 + 1] = y0 + hs[k];
                    pos[k * 3 + 2] = z0 + j * d / cells;
                }
            var idx = new List<int>(cells * cells * 6);
            for (int j = 0; j < cells; j++)
                for (int i = 0; i < cells; i++)
                {
                    int a = j * n + i, b = a + 1, c = a + n, e = c + 1;
                    idx.AddRange([a, c, b, b, c, e]);
                }
            return (pos, idx.ToArray());
        }
        catch { return null; }
    }
}
