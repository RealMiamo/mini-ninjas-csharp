using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// The entity catalogue: every prop of every shipped level (11,654 of them, each its own mesh, with
/// a picture), and the import that turns one into a library entity the moment it is picked
/// (mod_studio_app.le_place_catalogue + asset_library.import_prop, ported).
/// </summary>
/// <remarks>
/// (the author 2026-12-02: "we are missing the different textured versions of assets".) The C# palette only
/// listed the 136 entities already imported, so the snowy vase, the other rock walls, the C09 walls
/// and so on were not there. The Python studio browsed the whole catalogue and imported on drop.
/// The catalogue (catalogue.json) is built from the game by CatalogueBuild, its pictures with it
/// (thumbs_game, Api.Thumb).
/// </remarks>
static class Catalogue
{
    public sealed record Entry(string Id, string Name, string[] Materials, double[] Size, int Tris, bool Solid, Dictionary<string, int[]> Levels,
                               string Hit = "", bool Character = false, string[]? Names = null, string Helper = "",
                               string Title = "", int Bones = 0, Look[]? Looks = null, bool ModelOnly = false)
    {
        /// <summary>What to call it: the name of the thing, else the name its mesh has.</summary>
        public string Label => Title.Length > 0 ? Title : Name;
    }

    /// <summary>One look of an asset that has several (a rabbit is white, grey or brown): the game's number for it, and its name.</summary>
    public sealed record Look(int Variant, string Name);

    static (string Path, DateTime When, List<Entry> Rows)? _cache;

    public static void Forget() => _cache = null;

    /// <summary>The catalogue, copied in from the Python studio when this studio has none (or an older one).</summary>
    public static List<Entry> Load(string assetsDir)
    {
        var mine = Path.Combine(assetsDir, "catalogue.json");
        // ⚠ this studio's catalogue is built from the GAME (CatalogueBuild), never copied from the Python
        // studio (the author 2026-12-03: "it needs too get the assets from the game files connected too mod
        // launcher")
        if (!File.Exists(mine)) return [];
        var when = File.GetLastWriteTimeUtc(mine);
        if (_cache is { } c && c.Path == mine && c.When == when) return c.Rows;
        var rows = new List<Entry>();
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(mine)))
        {
            foreach (var e in doc.RootElement.GetProperty("entries").EnumerateArray())
            {
                try
                {
                    var levels = new Dictionary<string, int[]>();
                    if (e.TryGetProperty("levels", out var lv))
                        foreach (var p in lv.EnumerateObject()) levels[p.Name] = [.. p.Value.EnumerateArray().Select(x => x.GetInt32())];
                    rows.Add(new Entry(
                        e.GetProperty("id").GetString()!,
                        e.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "",
                        e.TryGetProperty("materials", out var ms) ? [.. ms.EnumerateArray().Select(x => x.GetString() ?? "")] : [],
                        e.TryGetProperty("size", out var sz) ? [.. sz.EnumerateArray().Select(x => x.GetDouble())] : [0, 0, 0],
                        e.TryGetProperty("tris", out var tr) ? tr.GetInt32() : 0,
                        e.TryGetProperty("solid", out var so) && so.ValueKind == JsonValueKind.True,
                        levels,
                        e.TryGetProperty("hit", out var ht) ? ht.GetString() ?? "" : "",
                        e.TryGetProperty("character", out var ch) && ch.ValueKind == JsonValueKind.True,
                        e.TryGetProperty("names", out var nms) && nms.ValueKind == JsonValueKind.Array ? [.. nms.EnumerateArray().Select(x => x.GetString() ?? "")] : null,
                        e.TryGetProperty("helper", out var hp) && hp.ValueKind == JsonValueKind.String ? hp.GetString() ?? "" : "",
                        e.TryGetProperty("title", out var ti) && ti.ValueKind == JsonValueKind.String ? ti.GetString() ?? "" : "",
                        e.TryGetProperty("bones", out var bo) && bo.ValueKind == JsonValueKind.Number ? bo.GetInt32() : 0,
                        e.TryGetProperty("looks", out var lo) && lo.ValueKind == JsonValueKind.Array ? [.. lo.EnumerateArray().Select(x => new Look(x.GetProperty("v").GetInt32(), x.GetProperty("name").GetString() ?? ""))] : null,
                        e.TryGetProperty("model_only", out var mo) && mo.ValueKind == JsonValueKind.True));
                }
                catch { }
            }
        }
        _cache = (mine, when, rows);
        return rows;
    }

    /// <summary>Whether an entry is the engine's own helper geometry (InsideBound, collision, cover boxes) -- nothing to place.</summary>
    public static bool IsHelper(Entry e) => e.Materials.Length > 0 && e.Materials.All(m => m.StartsWith("_Glacier/", StringComparison.Ordinal) || m.Length == 0);

    /// <summary>
    /// Whether an entry is a character's body (an enemy, an animal, a ninja): never a prop. ⚠ The
    /// catalogue keeps material names WITHOUT their folder ("Samurai_Mid_Blue", not
    /// "Characters/Ninja/Samurai_Mid_Blue"), so the old "under Characters/" test never matched: the
    /// captain's body was never found (the author 2026-12-03: "it doesent show up as a captain") and bodies
    /// slipped into the props. Character materials carry no "_ALL" (prop materials do) and are named
    /// for the character.
    /// </summary>
    public static bool IsCharacter(Entry e) => e.Materials.Length > 0 && e.Materials.Count(IsCharacterMaterial) * 2 > e.Materials.Length;

    static readonly string[] CharacterStems =
        ["Samurai_", "Shadow_Test", "Hiro", "Ninja_", "Futo", "Kunoichi", "Suzume", "Tora_", "Shun", "Tengu", "Villager", "Monk", "PortalMonk",
         "Ghost", "Assassin", "Clubby", "Warlord", "Boss", "Sniper", "Master_", "NinjaMaster"];

    public static bool IsCharacterMaterial(string m)
    {
        var s = m.Split('/')[^1];
        if (m.StartsWith("Characters/", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.EndsWith("_ALL", StringComparison.OrdinalIgnoreCase) || s.Contains("_ALL_", StringComparison.OrdinalIgnoreCase)) return false;
        return CharacterStems.Any(c => s.StartsWith(c, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A material name equal to <paramref name="shortName"/>, with or without its folder.</summary>
    public static bool SameMaterial(string m, string shortName) => m == shortName || m.EndsWith("/" + shortName, StringComparison.Ordinal);

    // ── import ──────────────────────────────────────────────────────────────────────────────

    static (string Zip, LevelFile Lv)? _lastLevel;

    public const string VertexAlphaFile = "valpha.json";

    /// <summary>
    /// The vertex alpha of a library prop's BLENDED passes, read once from a level that ships it and
    /// kept beside it (<see cref="VertexAlphaFile"/>: {"partN index": base64 bytes, one per vertex}).
    /// </summary>
    /// <remarks>
    /// (the author 2026-12-04: "remove the white parts in level editor thats not on the acually model".) A
    /// snowy pine's snow is a TRANS_ON_OPAQUE shell over its bark whose texture is plain opaque white:
    /// HOW MUCH snow shows is each vertex's alpha (byte +0x13, the colour's alpha, as on the terrain's
    /// paint pass). mesh.obj has no vertex colours, so the editor drew the whole shell solid white.
    /// Only passes whose material blends (RSTA BENA = 1) and whose alpha is not all 255 are kept; an
    /// empty file means "looked, none".
    /// </remarks>
    public static Dictionary<int, byte[]> VertexAlpha(string assetsDir, string id, Dictionary<string, PlaceAsset.Source> levels)
    {
        var dir = Path.Combine(assetsDir, "entities", id);
        var res = new Dictionary<int, byte[]>();
        var rec = JsonNode.Parse(PyStudio.JsonText(Path.Combine(dir, "asset.json"))) as JsonObject;
        bool found = false;
        foreach (var where in rec?["found_in"] as JsonArray ?? [])
        {
            if (where is not JsonObject w || !levels.TryGetValue(w["level"]?.ToString() ?? "", out var src)) continue;
            var vis = Prm.PropParts(src.Prm, src.Mat, (int)PyStudio.N(w["prim"])).Where(q => !q.Collision).ToList();
            if (vis.Count == 0 || PlaceAsset.PartsId(vis) != id) continue;
            found = true;
            for (int n = 0; n < vis.Count; n++)
            {
                var p = vis[n];
                if (p.Stride < 20 || PlaceAsset.RstaInt(src.Mat, p.Material, "BENA") != 1) continue;
                var a = new byte[p.VCount];
                for (int i = 0; i < p.VCount; i++) a[i] = p.Verts[i * p.Stride + 19];
                if (a.Any(x => x != 255)) res[n] = a;
            }
            break;
        }
        if (!found) return res;                                   // no level to read it from: ask again next time
        var o = new JsonObject();
        foreach (var (n, a) in res) o[n.ToString(CultureInfo.InvariantCulture)] = Convert.ToBase64String(a);
        File.WriteAllText(Path.Combine(dir, VertexAlphaFile), o.ToJsonString());
        return res;
    }

    /// <summary>
    /// asset_library.import_prop: one prop -- every visible pass, with its texture -- written into the
    /// library (entities/&lt;id&gt;/asset.json + mesh.obj + texN.png), its facing read from where it ships.
    /// </summary>
    public static string Import(string assetsDir, Entry e, Dictionary<string, PlaceAsset.Source> levels)
    {
        var dir = Path.Combine(assetsDir, "entities", e.Id);
        if (File.Exists(Path.Combine(dir, "asset.json")) && File.Exists(Path.Combine(dir, "mesh.obj"))) return e.Id;
        PlaceAsset.Source? src = null; int prim = 0;
        foreach (var (stem, prims) in e.Levels)
            if (prims.Length > 0 && levels.TryGetValue(stem, out var s)) { src = s; prim = prims[0]; break; }
        if (src is null) throw new InvalidOperationException("none of the levels that ship this prop are installed");
        var prm = src.Prm; var mat = src.Mat; var tex = src.Tex;
        var parts = Prm.PropParts(prm, mat, prim);
        var visible = parts.Where(p => !p.Collision).ToList();
        if (visible.Count == 0) throw new InvalidOperationException($"prim {prim} has nothing visible to import");
        var aid = PlaceAsset.PartsId(visible);
        if (aid != e.Id) throw new InvalidOperationException("the level's mesh is not the one the catalogue lists");
        Directory.CreateDirectory(dir);

        double[] lo = [1e30, 1e30, 1e30], hi = [-1e30, -1e30, -1e30];
        var pinfo = new JsonArray();
        for (int n = 0; n < visible.Count; n++)
        {
            var part = visible[n];
            foreach (var (x, y, z) in part.Positions())
            {
                lo[0] = Math.Min(lo[0], x); lo[1] = Math.Min(lo[1], y); lo[2] = Math.Min(lo[2], z);
                hi[0] = Math.Max(hi[0], x); hi[1] = Math.Max(hi[1], y); hi[2] = Math.Max(hi[2], z);
            }
            bool clear = Transparent(mat, part.Material);
            var rec = new JsonObject
            {
                ["index"] = n, ["material"] = part.Material, ["material_name"] = part.Name, ["verts"] = part.VCount,
                ["tris"] = Triangles(part).Count, ["txid"] = part.Txid ?? 0, ["transparent"] = clear,
                ["cull"] = PlaceAsset.RstaCull(mat, part.Material), ["helper"] = part.Helper,
            };
            if (part.Txid is { } txid && txid != 0 && TexDecode.Decode(tex, txid, clear ? true : null) is { } img)
            {
                var png = $"tex{n}.png";
                File.WriteAllBytes(Path.Combine(dir, png), Png(img.Rgba, img.W, img.H));
                rec["texture"] = png;
                rec["texture_name"] = TexName(tex, txid);
                rec["texture_size"] = new JsonArray(img.W, img.H);
            }
            pinfo.Add(rec);
        }
        var coll = parts.FirstOrDefault(p => p.Collision);
        var (ptoc, _) = Prm.Toc(prm);
        double[] bb = lo.Concat(hi).ToArray();
        if (Prm.Chunk(prm, ptoc, prim, 64) is { } po) bb = [.. Enumerable.Range(0, 6).Select(i => (double)LE32.F(prm, po + 32 + i * 4))];
        var (basis, world) = Pose(src.Zip, prim);
        var found = new JsonArray();
        foreach (var (stem, prims) in e.Levels) foreach (var p in prims) found.Add(new JsonObject { ["level"] = stem, ["prim"] = p });
        static JsonArray Arr(IEnumerable<double> v, int dp) => new([.. v.Select(x => (JsonNode)Math.Round(x, dp))]);
        var asset = new JsonObject
        {
            ["id"] = aid, ["name"] = e.Name,
            ["size"] = Arr([hi[0] - lo[0], hi[1] - lo[1], hi[2] - lo[2]], 1),
            ["bbox"] = Arr(bb, 2), ["vbbox"] = Arr(lo.Concat(hi), 3),
            ["verts"] = visible.Sum(p => p.VCount), ["tris"] = visible.Sum(p => Triangles(p).Count),
            ["parts"] = pinfo, ["solid"] = coll is not null,
            ["basis"] = basis is null ? null : Arr(basis, 6),
            ["pose_order"] = "math",
            ["collision_verts"] = coll?.VCount ?? 0,
            ["found_in"] = found,
            ["world_basis"] = world is null ? null : Arr(world, 6),
        };
        File.WriteAllText(Path.Combine(dir, "mesh.obj"), Obj(visible, e.Name));
        File.WriteAllText(Path.Combine(dir, "asset.json"), asset.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return aid;
    }

    /// <summary>source_pose / source_world_pose: the prop's own facing and its WORLD facing (ancestors folded in) where it ships.</summary>
    static (double[]? Own, double[]? World) Pose(string zip, int prim)
    {
        try
        {
            if (_lastLevel is not { } l || l.Zip != zip) { _lastLevel = (zip, LevelFile.Read(zip)); l = _lastLevel.Value; }
            var ins = l.Lv.ParsedPrp().Ins;
            var mats = Bounds.Matrices(ins);
            foreach (var (_, i, pid) in Bounds.Blocks(ins))
            {
                if (pid != prim) continue;
                var row = mats.FirstOrDefault(m => m.PrimIdx == i).Row;
                if (row is null) return (null, null);
                var own = Bounds.Transpose([.. row.Select(k => (double)ins[k].F)]);
                var anc = Bounds.AncestorMatrix(ins, SceneGraph.Walk(ins), mats, i);
                return (own, Bounds.MatMul(own, anc));
            }
        }
        catch { }
        return (null, null);
    }

    /// <summary>mat_transparent: blended or alpha-tested (BENA / ATST / BMOD 'TRANS' in its render state).</summary>
    internal static bool Transparent(byte[] mat, int idx)
    {
        try
        {
            var r = PlaceAsset.MatRsta(mat, idx);
            if (r is null) return false;
            for (int k = 0; k < r.Length / 12; k++)
            {
                uint t = LE32.U(r, k * 12), v = LE32.U(r, k * 12 + 4), x = LE32.U(r, k * 12 + 8);
                var tag = PlaceAsset.Tag(t);
                if ((x >> 16) == 1 && v != 0) { if (tag == "BMOD" && PlaceAsset.CStr(mat, (int)v) == "TRANS") return true; }
                else if ((x >> 16) == 0) { if (tag is "BENA" or "ATST" && LE32.F(r, k * 12 + 4) != 0) return true; }
                else if (tag is "BENA" or "ATST" && v != 0) return true;
            }
        }
        catch { }
        return false;
    }

    static string? TexName(byte[] tex, int txid)
    {
        foreach (var magic in new[] { "1TXD1TXD", "3TXD3TXD", "5TXD5TXD", "ABGRABGR", "4A614A61" })
        {
            var mag = Encoding.ASCII.GetBytes(magic);
            int pos = 0;
            while (true)
            {
                int i = tex.AsSpan(pos).IndexOf(mag);
                if (i < 0) break;
                i += pos; pos = i + 8;
                if (i + 12 > tex.Length || LE32.U(tex, i + 8) != (uint)txid) continue;
                int nu = Array.IndexOf(tex, (byte)0, i + 32);
                return nu > i + 32 ? Encoding.Latin1.GetString(tex, i + 32, nu - i - 32) : null;
            }
        }
        return null;
    }

    static List<(int A, int B, int C)> Triangles(PrmPart p)
    {
        var outl = new List<(int, int, int)>();
        if (p.Idx.Length < 4) return outl;
        int count = LE32.H(p.Idx, 2);
        for (int t = 0; t + 2 < count && 4 + (t + 2) * 2 + 2 <= p.Idx.Length; t += 3)
            outl.Add((LE32.H(p.Idx, 4 + t * 2), LE32.H(p.Idx, 4 + (t + 1) * 2), LE32.H(p.Idx, 4 + (t + 2) * 2)));
        return outl;
    }

    /// <summary>to_obj_parts: every visible pass as one OBJ, each its own group, raw game UVs (+20, when the stride holds them).</summary>
    static string Obj(List<PrmPart> parts, string name)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("# ").Append(name).Append(" -- imported from Mini Ninjas by Mod Studio\n").Append("o ").Append(name).Append('\n');
        int bas = 0;
        for (int n = 0; n < parts.Count; n++)
        {
            var p = parts[n];
            sb.Append("g part").Append(n).Append('\n');
            foreach (var (x, y, z) in p.Positions()) sb.Append(ci, $"v {x:0.0000} {y:0.0000} {z:0.0000}\n");
            bool uv = p.Stride >= 28;
            int uo = p.Stride == 52 ? 36 : 20;                                       // ⚠ a skinned vertex has its weights and bones first
            if (uv) for (int i = 0; i < p.VCount; i++) sb.Append(ci, $"vt {LE32.F(p.Verts, i * p.Stride + uo):0.00000} {LE32.F(p.Verts, i * p.Stride + uo + 4):0.00000}\n");
            foreach (var (a, b, c) in Triangles(p))
            {
                if (Math.Max(a, Math.Max(b, c)) >= p.VCount) continue;
                if (uv) sb.Append(ci, $"f {bas + a + 1}/{bas + a + 1} {bas + b + 1}/{bas + b + 1} {bas + c + 1}/{bas + c + 1}\n");
                else sb.Append(ci, $"f {bas + a + 1} {bas + b + 1} {bas + c + 1}\n");
            }
            bas += p.VCount;
        }
        return sb.ToString();
    }

    // ── a plain PNG writer (RGBA, no filter), so nothing outside .NET is needed ───────────────

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static uint Crc(byte[] data, int off, int len, uint crc = 0xFFFFFFFF)
    {
        for (int i = off; i < off + len; i++) crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    public static byte[] Png(byte[] rgba, int w, int h)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            var b = new byte[4 + data.Length];
            Encoding.ASCII.GetBytes(type).CopyTo(b, 0); data.CopyTo(b, 4);
            var len = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
            ms.Write(len); ms.Write(b);
            var crc = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc(b, 0, b.Length) ^ 0xFFFFFFFF);
            ms.Write(crc);
        }
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0), (uint)w);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)h);
        ihdr[8] = 8; ihdr[9] = 6;                                      // 8-bit RGBA
        Chunk("IHDR", ihdr);
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
                for (int y = 0; y < h; y++) { z.WriteByte(0); z.Write(rgba, y * w * 4, w * 4); }
            Chunk("IDAT", raw.ToArray());
        }
        Chunk("IEND", []);
        return ms.ToArray();
    }
}
