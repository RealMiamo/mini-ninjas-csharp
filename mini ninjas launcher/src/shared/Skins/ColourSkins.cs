using System.IO.Compression;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Launcher.Skins;

/// <summary>
/// The ninjas' own things in other colours: the presets (<see cref="Presets"/>: their suits and more in any colour),
/// and the monks' flute.
/// </summary>
public static class ColourSkins
{
    public static readonly SkinRow Monk = new("game|monk_flute|suzume.weapon", "suzume.weapon", "Monk's Flute", "", "", "coloured", default, "game|monk_flute");
    public static readonly SkinRow[] All = [Monk];

    /// <summary>A preset as a skin. Its <see cref="SkinRow.Print"/> is its colours.</summary>
    public static SkinRow Row(PresetRow p) => new($"preset|{p.Id}|{p.Part}", p.Part, p.Name, "", "", "coloured", p.Added, p.Colour);

    const string Made = "1";          // goes up when they would come out different
    static readonly object Gate = new();
    static readonly Dictionary<string, Rgba> _stock = [];

    /// <summary>The game's own picture of one of them, out of the player's game (kept in cache/ninjas).</summary>
    internal static Rgba Stock(string appDir, string gamePath, string slot)
    {
        lock (Gate)
        {
            if (_stock.TryGetValue(slot, out var had)) return had;
            var file = Path.Combine(appDir, "cache", "ninjas", slot + ".png");
            if (File.Exists(file)) try { return _stock[slot] = Png.Decode(File.ReadAllBytes(file)); } catch { }
            var name = ModCompiler.SlotTex[slot];
            // ⚠ in the first of the game's own levels that has it: Hiro and Futo are in C01, the others are not
            foreach (var path in Directory.GetDirectories(Path.Combine(gamePath, "Scenes", "Locations"), "C??").Order(StringComparer.OrdinalIgnoreCase)
                                          .SelectMany(d => Directory.GetFiles(d, "*.zip").Order(StringComparer.OrdinalIgnoreCase)))
            {
                if (Path.GetFileName(path).Contains("loader", StringComparison.OrdinalIgnoreCase)) continue;
                using var z = ZipFile.OpenRead(File.Exists(path + ".ORIG") ? path + ".ORIG" : path);
                if (z.Entries.FirstOrDefault(e => e.FullName.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) is not { } entry) continue;
                using var ms = new MemoryStream((int)entry.Length);
                using (var s = entry.Open()) s.CopyTo(ms);
                var tex = ms.ToArray();
                var one = MaterialSplit.TexEntries(tex).FirstOrDefault(e => e.Name == name);
                if (one.Name != name || TexDecode.Decode(tex, (int)one.Txid, false) is not { } pic) continue;
                var img = new Rgba(pic.W, pic.H);
                pic.Rgba.CopyTo(img.Pixels, 0);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, Png.Encode(img));
                return _stock[slot] = img;
            }
            throw new InvalidDataException($"{name} is not in this game");
        }
    }

    /// <summary>The picture of one of them.</summary>
    public static Rgba Picture(string appDir, string gamePath, SkinRow skin)
    {
        var kind = Presets.Of(skin.Part)!;
        var stock = Stock(appDir, gamePath, kind.Slot);
        var img = new Rgba(stock.Width, stock.Height);
        var to = img.Pixels;
        stock.Pixels.CopyTo(to, 0);
        for (int i = 0; i < to.Length; i += 4)
        {
            to[i + 3] = 255;
            // ⚠ the monks' flute is this one with a green light on it: their material multiplies the same picture
            if (skin.Id == Monk.Id) (to[i], to[i + 2]) = ((byte)(to[i] * 0.282f + 0.5f), (byte)(to[i + 2] * 0.451f + 0.5f));
        }
        if (skin.Id != Monk.Id) kind.Paint(to, img.Width, Presets.Read(kind, skin.Print));
        return img;
    }

    /// <summary>A mod that does nothing but paint it like this, for the launch to build like any other.</summary>
    public static string ModFile(string appDir, string gamePath, SkinRow skin)
    {
        var kind = Presets.Of(skin.Part)!;
        // (by its colours: a name may have anything in it, and a file's may not)
        var what = skin.Id == Monk.Id ? skin.Name : "Custom " + kind.Slot;
        var stem = skin.Id == Monk.Id ? $"{what} {Made}"
            : $"{what} {string.Join(' ', Presets.Read(kind, skin.Print).Select(c => Presets.Hidden(c) ? "none" : c.Length > 0 ? c.TrimStart('#') : "own"))} {Made}";
        return CharacterSkins.ModFile(appDir, stem,
            new JsonObject { ["textures"] = new JsonArray(new JsonObject { ["slot"] = kind.Slot, ["file"] = "picture.png" }) },
            what, ("picture.png", Png.Encode(Picture(appDir, gamePath, skin))));
    }

    /// <summary>Delete the ones made for colours nobody wears any more (or every colour there ever was would be kept).</summary>
    public static void Tidy(string appDir, List<string> inUse)
    {
        var dir = Path.Combine(appDir, "cache", "skins");
        if (!Directory.Exists(dir)) return;
        foreach (var old in Directory.GetFiles(dir, "Custom *.zip").Where(f => !inUse.Contains(f, StringComparer.OrdinalIgnoreCase))) try { File.Delete(old); } catch { }
    }
}
