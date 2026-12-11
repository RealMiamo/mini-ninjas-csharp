using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Launcher.Skins;

/// <summary>A look that comes out of the game itself: another character, worn by a ninja.</summary>
/// <param name="Key">"tengu" -- what a mod.json calls it, and (with the same name) the overlay's <c>costume</c>.</param>
/// <param name="Who">The ninja it is for.</param>
/// <param name="Level">A level the character is in.</param>
/// <param name="Donor">What the character is made of (its body's material).</param>
public sealed record CharacterLook(string Key, string Who, string Name, string Level, string Donor)
{
    public string Part => Who + ".body";
    public string Id => $"game|{Key}|{Part}";
    public SkinRow Row => new(Id, Part, Name, "", "", "character", default, Id);
}

/// <summary>The characters a ninja can be made to look like, built from the player's own game and kept in cache/ninjas.</summary>
public static class CharacterSkins
{
    public static readonly CharacterLook[] All =
    [
        new("tengu", "futo", "Dojo Tengu", "C01", "Characters/Ninja/Tengu"),
        new("tengu_winged", "futo", "Winged Tengu", "C01", "Characters/Ninja/Tengu2"),
        new("tengu_wanderer", "futo", "Wandering Tengu", "C02", "Characters/Ninja/Tengu_Wanderer"),
    ];

    /// <summary>The ninjas, by the material they wear (which also names their picture) and their own animations.</summary>
    static readonly Dictionary<string, (string Material, string Animations)> Ninjas = new() { ["futo"] = ("Characters/Ninja/Futo_01", "Futo") };

    const string Made = "1";          // goes up when they would come out different

    static string Dir(string appDir) => Path.Combine(appDir, "cache", "ninjas");
    static string FileOf(string appDir, CharacterLook look) => Path.Combine(Dir(appDir), $"{look.Who} as {look.Key} {Made}.skin");
    static readonly object Gate = new();

    public static CharacterSkin Get(string appDir, string gamePath, string who, string key)
    {
        var look = All.FirstOrDefault(l => l.Who == who && l.Key == key) ?? throw new InvalidDataException($"nothing called \"{key}\" for {who}");
        var file = FileOf(appDir, look);
        lock (Gate)
        {
            if (File.Exists(file)) try { return CharacterSkin.Load(file); } catch { }
            Build(appDir, gamePath, look.Level);
            return CharacterSkin.Load(file);
        }
    }

    /// <summary>What a look is drawn with in the Inventory: the points standing, as the ninja stands.</summary>
    public static DrawMesh Picture(string appDir, string gamePath, CharacterLook look)
    {
        var skin = Get(appDir, gamePath, look.Who, look.Key);
        var file = Path.ChangeExtension(FileOf(appDir, look), ".standing");
        var raw = File.ReadAllBytes(file);
        int n = skin.Points.Length / 52;
        var d = new DrawMesh { Pos = new Vector3[n], Uv = new Vector2[n], Idx = (int[])skin.Triangles.Clone(), Tex = skin.Picture };
        for (int i = 0; i < n; i++)
        {
            d.Pos[i] = new(BitConverter.ToSingle(raw, i * 12), BitConverter.ToSingle(raw, i * 12 + 4), -BitConverter.ToSingle(raw, i * 12 + 8));
            d.Uv[i] = new(BitConverter.ToSingle(skin.Points, i * 52 + 36), BitConverter.ToSingle(skin.Points, i * 52 + 40));
        }
        for (int t = 0; t + 2 < d.Idx.Length; t += 3) (d.Idx[t + 1], d.Idx[t + 2]) = (d.Idx[t + 2], d.Idx[t + 1]);
        d.MakeNormals();
        return d;
    }

    /// <summary>Build every look whose character is in that level.</summary>
    static void Build(string appDir, string gamePath, string level)
    {
        var dir = Path.Combine(gamePath, "Scenes", "Locations", level);
        var zip = Directory.EnumerateFiles(dir, "*.zip").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First(f => !Path.GetFileName(f).Contains("loader", StringComparison.OrdinalIgnoreCase));
        if (File.Exists(zip + ".ORIG")) zip += ".ORIG";
        byte[] prm, mat, tex, anm;
        using (var z = ZipFile.OpenRead(zip))
        {
            byte[] Bytes(string ext)
            {
                using var s = z.Entries.First(e => e.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)).Open();
                using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
            }
            (prm, mat, tex, anm) = (Bytes(".prm"), Bytes(".mat"), Bytes(".tex"), Bytes(".anm"));
        }
        Directory.CreateDirectory(Dir(appDir));
        foreach (var look in All.Where(l => l.Level == level))
        {
            var (material, animations) = Ninjas[look.Who];
            var on = Character.Find(prm, mat, material).First();
            var donor = Character.Find(prm, mat, look.Donor).First();
            var skin = Make(look, material, prm, mat, tex, donor, on);
            skin.Save(FileOf(appDir, look));
            var standing = Standing(new AnmFile(anm), animations, on, skin);
            var raw = new byte[standing.Length * 12];
            for (int i = 0; i < standing.Length; i++) { BitConverter.TryWriteBytes(raw.AsSpan(i * 12), standing[i].X); BitConverter.TryWriteBytes(raw.AsSpan(i * 12 + 4), standing[i].Y); BitConverter.TryWriteBytes(raw.AsSpan(i * 12 + 8), standing[i].Z); }
            File.WriteAllBytes(Path.ChangeExtension(FileOf(appDir, look), ".standing"), raw);
        }
        foreach (var old in Directory.EnumerateFiles(Dir(appDir)).Where(f => Path.GetExtension(f) is ".skin" or ".standing" && !Path.GetFileNameWithoutExtension(f).EndsWith(" " + Made, StringComparison.Ordinal)))
            try { File.Delete(old); } catch { }
    }

    /// <summary>
    /// The character's near meshes, and their pictures together on one sheet the size of the ninja's own: the body
    /// on the left three quarters, the wings in the top right corner, anything else under them.
    /// </summary>
    static CharacterSkin Make(CharacterLook look, string material, byte[] prm, byte[] mat, byte[] tex, Character donor, Character on)
    {
        const int W = 1024, H = 512;
        var sheet = new Rgba(W, H);
        var pieces = new List<CharacterSkin.Piece>();
        var spots = new Queue<(int X, int Y, int W, int H)>([(768, 0, 256, 256), (768, 256, 128, 128), (896, 256, 128, 128), (768, 384, 128, 128), (896, 384, 128, 128)]);
        var where = new Dictionary<int, (int X, int Y, int W, int H)>();
        foreach (var m in donor.Meshes.Where(m => m.Lod == 1).DistinctBy(m => m.Vertex).OrderByDescending(m => m.MaterialName == look.Donor).ThenByDescending(m => m.MaterialName.EndsWith("_Wings", StringComparison.Ordinal)))
        {
            bool body = m.MaterialName == look.Donor;
            if (!where.TryGetValue(m.Material, out var at))
            {
                if (MaterialSplit.MatDiffuseTxid(mat, m.Material) is not { } id || TexDecode.Decode(tex, (int)id) is not { } pic) continue;
                if (!body && spots.Count == 0) continue;
                at = where[m.Material] = body ? (0, 0, 768, H) : spots.Dequeue();
                var img = new Rgba(pic.W, pic.H);
                pic.Rgba.CopyTo(img.Pixels, 0);
                img = Solid(img).Resize(at.W, at.H);
                for (int y = 0; y < at.H; y++) Array.Copy(img.Pixels, y * at.W * 4, sheet.Pixels, ((at.Y + y) * W + at.X) * 4, at.W * 4);
            }
            pieces.Add(new(m, at.X / (float)W, at.Y / (float)H, at.W / (float)W, at.H / (float)H, BothSides: !body));
        }
        return CharacterSkin.Make(material, prm, donor, on, pieces, sheet);
    }

    /// <summary>What is see-through in the picture takes the colour of what is not: a ninja's material has no see-through.</summary>
    static Rgba Solid(Rgba img)
    {
        var outp = new Rgba(img.Width, img.Height);
        long r = 0, g = 0, b = 0, n = 0;
        for (int i = 0; i < img.Pixels.Length; i += 4)
            if (img.Pixels[i + 3] >= 128) { r += img.Pixels[i]; g += img.Pixels[i + 1]; b += img.Pixels[i + 2]; n++; }
        for (int i = 0; i < img.Pixels.Length; i += 4)
        {
            bool see = img.Pixels[i + 3] < 128 && n > 0;
            outp.Pixels[i] = see ? (byte)(r / n) : img.Pixels[i]; outp.Pixels[i + 1] = see ? (byte)(g / n) : img.Pixels[i + 1];
            outp.Pixels[i + 2] = see ? (byte)(b / n) : img.Pixels[i + 2]; outp.Pixels[i + 3] = 255;
        }
        return outp;
    }

    /// <summary>
    /// The points as the ninja stands at the start of an animation of theirs. A track's turn is the bone's own
    /// rows (as the game has them, the quaternion the other way about), and where it hangs comes with it.
    /// </summary>
    static Vector3[] Standing(AnmFile anm, string set, Character on, CharacterSkin skin)
    {
        var local = on.Bones.Select(b => b.Rest).ToArray();
        int id = anm.Collections.TryGetValue(set, out var list)
            ? list.FirstOrDefault(c => anm.Names[c].EndsWith("#stand_idle", StringComparison.OrdinalIgnoreCase), list.FirstOrDefault(c => anm.Names[c].EndsWith("#stand_tense", StringComparison.OrdinalIgnoreCase), -1)) : -1;
        if (id >= 0)
            foreach (var t in anm.Decode(id).Tracks)
            {
                int b = on.Route[t.BoneId];
                if (b >= local.Length) continue;
                var at = t.Pos.Length > 0 ? t.Pos[0] : local[b].Translation;
                if (t.Rot.Length > 0) local[b] = Matrix4x4.CreateFromQuaternion(t.Rot[0]);
                local[b].Translation = at;
            }
        var world = new Matrix4x4[local.Length];
        var done = new bool[local.Length];
        Matrix4x4 World(int b)
        {
            if (done[b]) return world[b];
            done[b] = true;
            int p = on.Bones[b].Parent;
            return world[b] = p < 0 ? local[b] : local[b] * World(p);
        }
        for (int b = 0; b < local.Length; b++) World(b);
        for (int b = 0; b < local.Length; b++) if (Matrix4x4.Invert(on.Bones[b].World, out var inv)) world[b] = inv * world[b];
        var outp = new Vector3[skin.Points.Length / 52];
        for (int i = 0; i < outp.Length; i++)
        {
            float F(int o) => BitConverter.ToSingle(skin.Points, i * 52 + o);
            var p = new Vector3(F(0), F(4), F(8));
            float[] w = [F(12), F(16), F(20), Math.Max(0, 1 - F(12) - F(16) - F(20))];
            for (int k = 0; k < 4; k++) if (w[k] > 0) outp[i] += w[k] * Vector3.Transform(p, world[skin.Points[i * 52 + 24 + k]]);
        }
        return outp;
    }

    // ── for the launch ──────────────────────────────────────────────────────────────────────

    /// <summary>A mod that does nothing but put this look on its ninja, for the launch to build like any other.</summary>
    public static string ModFile(string appDir, CharacterLook look) =>
        ModFile(appDir, $"{look.Name} {Made}", new JsonObject { ["characters"] = new JsonObject { [look.Who] = look.Key } }, look.Name);

    internal static string ModFile(string appDir, string stem, JsonObject changes, string name, params (string Name, byte[] Bytes)[] files)
    {
        var dir = Path.Combine(appDir, "cache", "skins");
        var file = Path.Combine(dir, stem + ".zip");
        if (File.Exists(file)) return file;
        Directory.CreateDirectory(dir);
        using (var z = new ZipArchive(File.Create(file + ".part"), ZipArchiveMode.Create))
        {
            var man = new JsonObject { ["name"] = name, ["format"] = "studio-declarative-1", ["changes"] = changes };
            foreach (var (path, bytes) in files.Prepend(("mod.json", Encoding.UTF8.GetBytes(man.ToJsonString()))))
            {
                var e = z.CreateEntry(path);
                e.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var s = e.Open();
                s.Write(bytes);
            }
        }
        File.Move(file + ".part", file, overwrite: true);
        return file;
    }
}
