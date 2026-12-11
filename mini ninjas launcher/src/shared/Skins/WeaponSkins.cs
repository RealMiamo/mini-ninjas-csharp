using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Launcher.Skins;

/// <summary>A weapon somebody else in the game carries, for a ninja to carry instead of their own.</summary>
/// <param name="Weapon">"sword" or "hammer": what it goes in place of (<see cref="WeaponSwap"/>).</param>
/// <param name="Level">A level it is in.</param>
/// <param name="Meshes">What it is made of: the material and how many points.</param>
/// <param name="Tall">How tall it is there (the samurai have the same sword in two sizes).</param>
/// <param name="OwnPicture">Is it drawn with a picture the ninja's own weapon does not have?</param>
/// <param name="Size">How much of its size it keeps.</param>
/// <param name="Move">Where in the hand it goes, after that.</param>
/// <param name="Fittings">What colour (0xRRGGBB) a sword's fittings are made, if not the one they have.</param>
/// <param name="Stand">How it lies in its own level, if not the way every held thing does (<see cref="WeaponSkin.Turned"/>).</param>
/// <param name="DrawnLike">What its picture is found by in every level, if its own meshes are only in a few (<see cref="WeaponSkin.Donor"/>).</param>
public sealed record WeaponLook(string Key, string Part, string Weapon, string Name, string Level, (string Material, int Count)[] Meshes, float Tall, bool OwnPicture, float Size, Vector3 Move, int? Fittings = null,
                                Upright? Stand = null, (string Material, int Count)[]? DrawnLike = null)
{
    public string Id => $"game|{Key}|{Part}";
    public SkinRow Row => new(Id, Part, Name, "", "", "held", default, Id);
}

/// <summary>A held thing whose handle runs along <paramref name="Axis"/> through <paramref name="Grip"/> (in its own level's numbers).</summary>
public sealed record Upright(Vector3 Axis, Vector3 Grip);

/// <summary>The weapons of the game a ninja can carry, built from the player's own game and kept in cache/ninjas.</summary>
public static class WeaponSkins
{
    const int Gold = 0xFFB300, Steel = 0xE0EFF7;      // the game's own

    // ⚠ ABOVE All: what is further down is not there yet when All is made
    static readonly (string, int)[] Fool = [("Weapons/Sword_Ninja_01_WPN_LN", 393), ("Weapons/Sword_Ninja_01_WPN_LN", 180)];
    // (the middle of its handle: 71.6, -100, 12.7 and 61.9, -25, 21.1; held 20 up, under the guard)
    static readonly Upright FoolStands = new(new(-0.129f, 1, 0.112f), new(56.12f, 20, 26.14f));

    public static readonly WeaponLook[] All =
    [
        // the same handle as Hiro's own, so nothing to fit: the small samurai's (the bigger ones' is 123 tall)
        new("samurai_sword", "hiro.weapon", "sword", "Samurai Sword", "C01", [("Weapons/Sword_Ninja_01_WPN_LN", 299)], 93, false, 1, Vector3.Zero, Gold),
        // the two of them in each other's colours: theirs is gold where his is steel
        new("samurai_sword_steel", "hiro.weapon", "sword", "Silver Samurai", "C01", [("Weapons/Sword_Ninja_01_WPN_LN", 299)], 93, false, 1, Vector3.Zero, Steel),
        new("hiro_sword_gold", "hiro.weapon", "sword", "Gold Hiro Sword", "C01", [("Weapons/Sword_Ninja_01_WPN_LN", 244)], 82, false, 1, Vector3.Zero, Gold),
        // as thick as the hammer's handle already; held lower down, or its end would be in the ground
        new("tengu_staff", "futo.weapon", "hammer", "Dojo Tengu's Staff", "C01", [("Weapons/Staff_Tengu_WPN", 166), ("Weapons/Staff_Tengu_WPN", 224)], 206, true, 1, new(5.4f, 40, 0.7f)),
        // made for hands twice the size of his: at half size its handle is as thick as his hammer's, and it is held
        // by the end like the hammer, so his left hand (50 to 66 up) is below the thick part
        new("samurai_club", "futo.weapon", "hammer", "Big Samurai's Club", "C03", [("Weapons/Club_Samurai_Large_WPN_LN", 567), ("Weapons/Club_Samurai_Large_WPN_LN", 77)], 337, false, 0.5f, new(4, 36, 0.7f)),
        // the Earth Boss's (C03's boss chamber, and C11 and C15): 783 tall, lying at a slant, the ring at its end a mesh of its
        // own. Its handle stood up and put where theirs is: Hiro's hand right under its guard like his own sword's; Futo's two
        // hands (0 and 50 to 66 up) along its long handle, the ring at the bottom. Drawn with the sword's picture, which Futo's
        // hammer does not have: found by Hiro's sword, which every level has.
        new("fool_sword", "hiro.weapon", "sword", "Lumbering Fool's Sword", "C03", Fool, 783, false, 0.16f, new(7.8f, -2.6f, 0), Stand: FoolStands),
        new("fool_sword", "futo.weapon", "hammer", "Lumbering Fool's Sword", "C03", Fool, 783, true, 0.3f, new(18.4f, 56, 0.5f), Stand: FoolStands, DrawnLike: [("Weapons/Sword_Ninja_01_WPN_LN", 244)]),
    ];


    const string Made = "2";          // goes up when they would come out different

    static string FileOf(string appDir, WeaponLook look) => Path.Combine(appDir, "cache", "ninjas", $"{look.Weapon} as {look.Key} {Made}.weapon");
    static readonly object Gate = new();

    public static WeaponSkin Get(string appDir, string gamePath, string weapon, string key)
    {
        var look = All.FirstOrDefault(l => l.Weapon == weapon && l.Key == key) ?? throw new InvalidDataException($"nothing called \"{key}\" to carry");
        var file = FileOf(appDir, look);
        lock (Gate)
        {
            if (File.Exists(file)) try { return WeaponSkin.Load(file); } catch { }
            var skin = Build(gamePath, look);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            skin.Save(file);
            foreach (var old in Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.weapon").Where(f => !Path.GetFileNameWithoutExtension(f).EndsWith(" " + Made, StringComparison.Ordinal)))
                try { File.Delete(old); } catch { }
            return skin;
        }
    }

    static WeaponSkin Build(string gamePath, WeaponLook look)
    {
        var dir = Path.Combine(gamePath, "Scenes", "Locations", look.Level);
        foreach (var path in Directory.EnumerateFiles(dir, "*.zip").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(path).Contains("loader", StringComparison.OrdinalIgnoreCase)) continue;
            using var z = ZipFile.OpenRead(File.Exists(path + ".ORIG") ? path + ".ORIG" : path);
            byte[] Bytes(string ext)
            {
                using var s = z.Entries.First(e => e.FullName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)).Open();
                using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
            }
            byte[] prm, mat;
            try { (prm, mat) = (Bytes(".prm"), Bytes(".mat")); } catch { continue; }
            WeaponSkin? best = null; float off = 8;
            foreach (var (_, meshes) in WeaponSwap.Find(prm, mat, look.Meshes))
            {
                var (points, tris) = WeaponSwap.Read(prm, meshes);
                var skin = new WeaponSkin { Donor = look.OwnPicture ? look.DrawnLike ?? look.Meshes : [], Points = points, Triangles = tris, Picture = new Rgba(4, 4) };
                var (lo, hi) = skin.Box();
                if (Math.Abs(hi.Y - lo.Y - look.Tall) is var d && d >= off) continue;
                off = d;
                var pic = MaterialSplit.MatDiffuseTxid(mat, meshes[0].Material) is { } id ? TexDecode.Decode(Bytes(".tex"), (int)id) : null;
                var img = new Rgba(pic?.W ?? 4, pic?.H ?? 4);
                if (pic is { } dec) dec.Rgba.CopyTo(img.Pixels, 0);
                for (int i = 3; i < img.Pixels.Length; i += 4) img.Pixels[i] = 255;
                if (look.Stand is { } stand) points = WeaponSkin.Turned(points, stand.Axis, stand.Grip);
                points = WeaponSkin.Fit(points, look.Size, look.Move);
                if (look.Fittings is { } metal) points = WeaponSkin.Coloured(points, points.Length / 40, metal);
                best = new WeaponSkin { Donor = skin.Donor, Points = points, Triangles = tris, Picture = img, Fittings = look.Fittings };
            }
            if (best is not null) return best;
        }
        throw new InvalidDataException($"{look.Name} is not in this game's {look.Level}");
    }

    /// <summary>What it is drawn with in the Inventory.</summary>
    public static DrawMesh Picture(string appDir, string gamePath, WeaponLook look)
    {
        var skin = Get(appDir, gamePath, look.Weapon, look.Key);
        int n = skin.Points.Length / 40;
        var d = new DrawMesh { Pos = new Vector3[n], Uv = new Vector2[n], Tint = new Vector3[n], Idx = (int[])skin.Triangles.Clone(), Tex = skin.Picture };
        for (int i = 0; i < n; i++) { var p = skin.At(i); d.Pos[i] = new(p.X, p.Y, -p.Z); d.Uv[i] = skin.Uv(i); d.Tint[i] = skin.Colour(i); }
        for (int t = 0; t + 2 < d.Idx.Length; t += 3) (d.Idx[t + 1], d.Idx[t + 2]) = (d.Idx[t + 2], d.Idx[t + 1]);
        d.MakeNormals();
        return d;
    }

    /// <summary>A mod that does nothing but put this in its ninja's hand, for the launch to build like any other.</summary>
    public static string ModFile(string appDir, WeaponLook look) =>
        // (one name for two ninjas' is two mods)
        CharacterSkins.ModFile(appDir, $"{look.Name}{(All.Count(l => l.Name == look.Name) > 1 ? " " + look.Part.Split('.')[0] : "")} {Made}", new JsonObject { ["weapons"] = new JsonObject { [look.Weapon] = look.Key } }, look.Name);
}
