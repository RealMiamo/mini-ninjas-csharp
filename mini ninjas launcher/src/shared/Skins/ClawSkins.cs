using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Launcher.Skins;

/// <summary>
/// The weapons a ninja can carry one in each hand (<see cref="WeaponSkins"/>, the ones for <see cref="ClawSwap.Hands"/>:
/// Tora instead of his claws, Shun instead of his bow), with their pictures made room in (<see cref="ClawSwap"/>),
/// built from the player's own game and kept in cache/ninjas.
/// </summary>
public static class ClawSkins
{
    const string Made = "1";          // goes up when they would come out different
    /// <summary>A level they are all in, and so are their pictures.</summary>
    const string Level = "C02";

    static string FileOf(string appDir, ClawSwap.Hands hands, string key) => Path.Combine(appDir, "cache", "ninjas", $"{hands.Weapon} as {key} {Made}.claws");
    static readonly object Gate = new();

    public static IEnumerable<WeaponLook> All => WeaponSkins.All.Where(l => ClawSwap.For(l.Weapon) is not null);

    public static ClawSkin Get(string appDir, string gamePath, string weapon, string key)
    {
        var hands = ClawSwap.For(weapon) ?? throw new InvalidDataException($"nobody holds a \"{weapon}\" in each hand");
        var file = FileOf(appDir, hands, key);
        lock (Gate)
        {
            if (File.Exists(file)) try { return ClawSkin.Load(file); } catch { }
            var held = WeaponSkins.Get(appDir, gamePath, weapon, key);
            var (body, shine) = Pictures(gamePath, hands);
            var skin = ClawSkin.Make(held, body, shine);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            skin.Save(file);
            foreach (var old in Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.claws").Where(f => !Path.GetFileNameWithoutExtension(f).EndsWith(" " + Made, StringComparison.Ordinal)))
                try { File.Delete(old); } catch { }
            return skin;
        }
    }

    /// <summary>Their picture and the one that says where they shine, as the game has them.</summary>
    static (Rgba Picture, Rgba Shine) Pictures(string gamePath, ClawSwap.Hands hands)
    {
        var dir = Path.Combine(gamePath, "Scenes", "Locations", Level);
        foreach (var path in Directory.EnumerateFiles(dir, "*.zip").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(path).Contains("loader", StringComparison.OrdinalIgnoreCase)) continue;
            using var z = ZipFile.OpenRead(File.Exists(path + ".ORIG") ? path + ".ORIG" : path);
            if (z.Entries.FirstOrDefault(e => e.FullName.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) is not { } te) continue;
            byte[] tex;
            using (var s = te.Open()) { using var ms = new MemoryStream(); s.CopyTo(ms); tex = ms.ToArray(); }
            // (in the order Tex.PlanDxt1 counts them: the picture, then where they shine)
            var theirs = MaterialSplit.TexEntries(tex).Where(e => e.Name == hands.Picture).ToList();
            if (theirs.Count < 2) continue;
            Rgba Read(uint id)
            {
                var d = TexDecode.Decode(tex, (int)id) ?? throw new InvalidDataException($"{hands.Who}'s picture would not open");
                var img = new Rgba(d.W, d.H);
                d.Rgba.CopyTo(img.Pixels, 0);
                return img;
            }
            return (Read(theirs[0].Txid), Read(theirs[1].Txid));
        }
        throw new InvalidDataException($"{hands.Who}'s pictures are not in this game's {Level}");
    }

    /// <summary>
    /// A mod that does nothing but put this in their hands, for the launch to build like any other. With their
    /// picture as they are worn (painted), if they are not in their own: the weapon's mod is the one that makes their
    /// picture, so it brings that one along.
    /// </summary>
    public static string ModFile(string appDir, WeaponLook look, Rgba? body)
    {
        var hands = ClawSwap.For(look.Weapon) ?? throw new InvalidDataException($"nobody holds a \"{look.Weapon}\" in each hand");
        var changes = new JsonObject { ["weapons"] = new JsonObject { [hands.Weapon] = look.Key } };
        if (body is null) return CharacterSkins.ModFile(appDir, $"{look.Name} {hands.Part} {Made}", changes, look.Name);
        var png = Png.Encode(body);
        var stamp = Convert.ToHexString(SHA256.HashData(png))[..10].ToLowerInvariant();
        return CharacterSkins.ModFile(appDir, $"{look.Name} {hands.Part} {Made} {stamp}", changes, look.Name, ($"{hands.Part}.png", png));
    }
}
