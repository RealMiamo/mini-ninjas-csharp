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
/// <param name="Variant">Which of the character's looks (0: all its meshes): one character can be several (the samurai
/// with a helmet or a straw hat, with a flag on their back...).</param>
/// <param name="Leave">What of it is not taken (by its material): see-through glows and the shadow under it.</param>
/// <param name="NoTie">The ninja's head ribbon (Hiro's, a cloth of its own) is not worn with it.</param>
/// <param name="Mobile">Not from this game: one of <see cref="MobileOutfits"/>.</param>
/// <param name="Paint">Only a picture for the ninja as they are: the texture slot it goes in (<see cref="MobileOutfits.Painted"/>).</param>
public sealed record CharacterLook(string Key, string Who, string Name, string Level, string Donor, int Variant = 0, string[]? Leave = null, bool NoTie = false, bool Mobile = false, string? Paint = null)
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
        // the ninja village's grown-ups (C02 only): a person's skeleton, Hiro's own but for his face and forearm twist
        new("villager", "hiro", "Villager", "C02", "Characters/Ninja/Villager_01", NoTie: true),
        // the samurai everybody fights (the author 2026-12-13): the small one, 48 bones all named as Hiro's. Gray is look 1 (its
        // material is "Samurai_Small_01", blue-gray), red look 5 (the same model, another material); without the shadow
        // under them and ⚠ without their glowing eyes: drawn solid they were faint rings under the helmet, and they took
        // the room on the sheet Hiro's own picture needs (his headband ribbon is drawn with it: it got samurai on it)
        new("samurai_gray", "hiro", "Gray Samurai", "C01", "Characters/Ninja/Samurai_Small_01", 1, ["Glow", "Shadow"], NoTie: true),
        new("samurai_red", "hiro", "Red Samurai", "C01", "Characters/Ninja/Samurai_Small_Red", 5, ["Glow", "Shadow"], NoTie: true),
        // the Ninja Master and Ashida the samurai warlord (the author 2026-12-13): both 56 of Hiro's 57 bones by name (all but
        // "weapon attach back"); their own extra bones (his cape and beard, Ashida's lips, belt and armour wings) follow
        // their parents. The Master is in C01 only, without the straw hat he wears (Hiro keeps his own). Ashida only in
        // the boss rooms, C07's taken: ⚠ C03's (and C11's, C15's) .anm is one AnmFile cannot read, and the Inventory's
        // standing pose comes from it. Looks 1 and 2 are him unhurt (the same), 3 to 6 the boss fight's damaged
        // pictures (Warlord_80 .. _20); without his glow, for the room on the sheet Hiro's ribbon needs (see the samurai)
        new("master", "hiro", "Ninja Master", "C01", "Characters/Ninja/Master", 1, ["Hat_01"]),
        new("warlord", "hiro", "Ashida", "C07", "Characters/Ninja/Warlord", 1, ["Glow"], NoTie: true),
        // his and his friends' outfits from the phone game (their level is where the ninja is read from)
        .. MobileOutfits.Looks(),
    ];

    /// <summary>A ninja who can wear a look.</summary>
    /// <param name="Material">What they are found by (their body's material).</param>
    /// <param name="Picture">The name of their picture, when it is not their material's.</param>
    /// <param name="Animations">Their own animations (for how they stand in the Inventory).</param>
    /// <param name="Size">How much thicker a look's arms and legs and body come out on them (<see cref="CharacterSwap.Fit"/>).</param>
    /// <param name="Head">The same for its head.</param>
    /// <param name="Tilt">How far its head looks down.</param>
    /// <param name="Keep">What of theirs stays on (by its material).</param>
    /// <param name="Level">A level they and their own animations are in (for a body a mod brings: <see cref="PictureOf"/>).</param>
    sealed record Ninja(string Material, string Picture, string Animations, float Size, float Head, float Tilt, string[] Keep, string Level = "C01");

    static readonly Dictionary<string, Ninja> Ninjas = new()
    {
        ["futo"] = new("Characters/Ninja/Futo_01", "Characters/Ninja/Futo_01", "Futo", 1.15f, 1.15f, 0.2f, []),
        // Hiro: a child next to a villager (his head is a grown-up's, his body small), and his backpack stays on
        ["hiro"] = new("Characters/Ninja/Ninja01_All", "Characters/Ninja/MiniNinja01", "Ninja", 0.85f, 1f, 0f, ["Scroll"]),
        // the others wear only bodies of a mod's own (Mod Studio, the author 2026-12-23), so only how they stand matters: all
        // of them stand in C02 (the ninja village), with their own animations
        ["suzume"] = new("Characters/Ninja/Suzume", "Characters/Ninja/Suzume", "Suzume", 1f, 1f, 0f, [], "C02"),
        ["tora"] = new("Characters/Ninja/Tora", "Characters/Ninja/Tora", "Tora", 1f, 1f, 0f, [], "C02"),
        ["kunoichi"] = new("Characters/Ninja/Kunoichi_01", "Characters/Ninja/Kunoichi_01", "NinjaGirl", 1f, 1f, 0f, [], "C02"),
        ["shun"] = new("Characters/Ninja/Sniper", "Characters/Ninja/Sniper_01", "Sniper", 1f, 1f, 0f, [], "C02"),
    };

    // 2: the boat stays (a Tengu Futo sat on the water); Hiro's looks. 3: Ashida's and the Master's own faces.
    // 4: no head ribbon on the villager, the samurai and Ashida
    const string Made = "4";          // goes up when they would come out different

    static string Dir(string appDir) => Path.Combine(appDir, "cache", "ninjas");
    static string FileOf(string appDir, CharacterLook look) => Path.Combine(Dir(appDir), $"{look.Who} as {look.Key} {(look.Mobile ? MobileOutfits.Made + " " : "")}{Made}.skin");
    static readonly object Gate = new();

    public static CharacterSkin Get(string appDir, string gamePath, string who, string key)
    {
        var look = All.FirstOrDefault(l => l.Who == who && l.Key == key) ?? throw new InvalidDataException($"nothing called \"{key}\" for {who}");
        var file = FileOf(appDir, look);
        lock (Gate)
        {
            // (one that cannot be read is made again: Build leaves those that are there)
            if (File.Exists(file)) try { return CharacterSkin.Load(file); } catch { try { File.Delete(file); } catch { } }
            Build(appDir, gamePath, look.Level);
            return CharacterSkin.Load(file);
        }
    }

    /// <summary>What a look is drawn with in the Inventory: the points standing, as the ninja stands.</summary>
    public static DrawMesh Picture(string appDir, string gamePath, CharacterLook look)
    {
        var skin = Get(appDir, gamePath, look.Who, look.Key);
        return Drawn(skin, File.ReadAllBytes(Path.ChangeExtension(FileOf(appDir, look), ".standing")));
    }

    /// <summary>
    /// A look a mod brings itself (Mod Studio, the author 2026-12-22: someone's own model as Hiro's body), drawn as the others are:
    /// standing as the ninja stands. How it stands is kept in cache/ninjas by what it is (<paramref name="print"/>).
    /// </summary>
    public static DrawMesh PictureOf(string appDir, string gamePath, string who, CharacterSkin skin, string print)
    {
        int n = skin.Points.Length / 52;
        var file = Path.Combine(Dir(appDir), $"{who} as mod {print} {Made}.standing");
        byte[]? raw = File.Exists(file) ? File.ReadAllBytes(file) : null;
        if (raw is null || raw.Length != n * 12)
        {
            Vector3[] standing;
            try
            {
                var ninja = Ninjas[who];
                // (a level the ninja and their own animations are in)
                var (prm, mat, _, anm) = Read(gamePath, ninja.Level);
                var on = Character.Find(prm, mat, ninja.Material).First();
                standing = on.Bones.Select(b => b.Name).SequenceEqual(skin.Bones) ? Standing(new AnmFile(anm), ninja.Animations, on, skin) : AsMade(skin);
            }
            catch { standing = AsMade(skin); }          // arms out, but a picture
            raw = new byte[n * 12];
            for (int i = 0; i < n; i++) { BitConverter.TryWriteBytes(raw.AsSpan(i * 12), standing[i].X); BitConverter.TryWriteBytes(raw.AsSpan(i * 12 + 4), standing[i].Y); BitConverter.TryWriteBytes(raw.AsSpan(i * 12 + 8), standing[i].Z); }
            try { Directory.CreateDirectory(Dir(appDir)); File.WriteAllBytes(file, raw); } catch { }
        }
        return Drawn(skin, raw);
    }

    static Vector3[] AsMade(CharacterSkin skin) =>
        [.. Enumerable.Range(0, skin.Points.Length / 52).Select(i => new Vector3(BitConverter.ToSingle(skin.Points, i * 52), BitConverter.ToSingle(skin.Points, i * 52 + 4), BitConverter.ToSingle(skin.Points, i * 52 + 8)))];

    /// <summary>A level's model, materials, pictures and animations (its first zip; the untouched copy if a launch changed it).</summary>
    static (byte[] Prm, byte[] Mat, byte[] Tex, byte[] Anm) Read(string gamePath, string level)
    {
        var dir = Path.Combine(gamePath, "Scenes", "Locations", level);
        var zip = Directory.EnumerateFiles(dir, "*.zip").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First(f => !Path.GetFileName(f).Contains("loader", StringComparison.OrdinalIgnoreCase));
        if (File.Exists(zip + ".ORIG")) zip += ".ORIG";
        using var z = ZipFile.OpenRead(zip);
        byte[] Bytes(string ext)
        {
            using var s = z.Entries.First(e => e.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)).Open();
            using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
        }
        return (Bytes(".prm"), Bytes(".mat"), Bytes(".tex"), Bytes(".anm"));
    }

    /// <summary>A look's points where they stand (12 bytes each), with its picture.</summary>
    static DrawMesh Drawn(CharacterSkin skin, byte[] raw)
    {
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
        var (prm, mat, tex, anm) = Read(gamePath, level);
        Directory.CreateDirectory(Dir(appDir));
        var clips = new AnmFile(anm);
        foreach (var look in All.Where(l => l.Level == level && l.Paint is null && (!l.Mobile || MobileOutfits.Here(appDir))))
        {
            // (nothing about it has changed: a look added to this level later, or the phone game's file put here)
            if (File.Exists(FileOf(appDir, look)) && File.Exists(Path.ChangeExtension(FileOf(appDir, look), ".standing"))) continue;
            var ninja = Ninjas[look.Who];
            var on = Character.Find(prm, mat, ninja.Material).First();
            var skin = look.Mobile ? Mobile(appDir, look, ninja, mat, tex, on) : Make(look, ninja, prm, mat, tex, Character.Find(prm, mat, look.Donor).First(), on);
            skin.Save(FileOf(appDir, look));
            var standing = Standing(clips, ninja.Animations, on, skin);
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
    static CharacterSkin Make(CharacterLook look, Ninja ninja, byte[] prm, byte[] mat, byte[] tex, Character donor, Character on)
    {
        const int W = 1024, H = 512;
        var sheet = new Rgba(W, H);
        var pieces = new List<CharacterSkin.Piece>();
        var spots = new Queue<(int X, int Y, int W, int H)>([(768, 0, 256, 256), (768, 256, 128, 128), (896, 256, 128, 128), (768, 384, 128, 128), (896, 384, 128, 128)]);
        var where = new Dictionary<int, (int X, int Y, int W, int H)>();
        foreach (var m in donor.Meshes.Where(m => m.Lod == 1 && (look.Variant == 0 || m.Variant == look.Variant) && !(look.Leave ?? []).Any(x => m.MaterialName.Contains(x, StringComparison.Ordinal))).DistinctBy(m => m.Vertex).OrderByDescending(m => m.MaterialName == look.Donor).ThenByDescending(m => m.MaterialName.EndsWith("_Wings", StringComparison.Ordinal)))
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
        // the ninja's own picture in the column on the right when the look leaves it free, for their other things
        // drawn with it (Hiro's headband ribbon), which then look as they did
        float[]? own = null;
        if (spots.Count == 5 && OwnPicture(ninja, mat, tex, on) is { } mine) { InColumn(sheet, mine); own = Column; }
        var skin = CharacterSkin.Make(ninja.Material, prm, donor, on, pieces, sheet, ninja.Size, ninja.Head, ninja.Tilt);
        return new CharacterSkin { Material = skin.Material, PictureName = ninja.Picture, Keep = ninja.Keep, Own = own, NoTie = look.NoTie, Bones = skin.Bones, Points = skin.Points, Triangles = skin.Triangles, Picture = skin.Picture };
    }

    /// <summary>The right quarter of the sheet, where the ninja's own picture is kept (x, y, width, height, 0..1).</summary>
    static float[] Column => [0.75f, 0, 0.25f, 1];

    static void InColumn(Rgba sheet, Rgba own)
    {
        int at = sheet.Width * 3 / 4, w = sheet.Width - at;
        var img = own.Resize(w, sheet.Height);
        for (int y = 0; y < sheet.Height; y++) Array.Copy(img.Pixels, y * w * 4, sheet.Pixels, (y * sheet.Width + at) * 4, w * 4);
    }

    /// <summary>The ninja's own picture, as the level has it.</summary>
    static Rgba? OwnPicture(Ninja ninja, byte[] mat, byte[] tex, Character on)
    {
        if (MaterialSplit.MatDiffuseTxid(mat, on.Meshes.First(m => m.MaterialName == ninja.Material).Material) is not { } id || TexDecode.Decode(tex, (int)id) is not { } pic) return null;
        var img = new Rgba(pic.W, pic.H);
        pic.Rgba.CopyTo(img.Pixels, 0);
        return Solid(img);
    }

    /// <summary>One of the phone game's outfits: made for this skeleton, so it is put on as it is.</summary>
    static CharacterSkin Mobile(string appDir, CharacterLook look, Ninja ninja, byte[] mat, byte[] tex, Character on)
    {
        string[] bones = [.. on.Bones.Select(b => b.Name)];
        var (points, tris, picture) = MobileOutfits.Outfit(appDir, look.Key, bones, OwnPicture(ninja, mat, tex, on) ?? throw new InvalidDataException("the ninja has no picture here"), InColumn);
        // (Futo's head is the same as here, so his straw hat fits it)
        return new CharacterSkin { Material = ninja.Material, PictureName = ninja.Picture, Keep = look.Who == "futo" ? [.. ninja.Keep, "/Hat"] : ninja.Keep, Own = Column, NoTie = look.NoTie, Fine = true, Bones = bones, Points = points, Triangles = tris, Picture = picture };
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
    public static string ModFile(string appDir, string gamePath, CharacterLook look)
    {
        var stem = $"{look.Name} {(look.Mobile ? $"(mobile {MobileOutfits.Made}) " : "")}{Made}";
        if (look.Paint is null) return ModFile(appDir, stem, new JsonObject { ["characters"] = new JsonObject { [look.Who] = look.Key } }, look.Name);
        return Kept(appDir, stem) ?? ModFile(appDir, stem, new JsonObject { ["textures"] = new JsonArray(new JsonObject { ["slot"] = look.Paint, ["file"] = "picture.png" }) },
                                             look.Name, ("picture.png", Png.Encode(MobileOutfits.Painted(appDir, gamePath, look))));
    }

    static string? Kept(string appDir, string stem) => Path.Combine(appDir, "cache", "skins", stem + ".zip") is var f && File.Exists(f) ? f : null;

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
