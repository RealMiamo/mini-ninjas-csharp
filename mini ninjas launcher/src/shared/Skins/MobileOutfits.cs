using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Launcher.Skins;

/// <summary>
/// Outfits from Mini Ninjas Mobile (the phone game of 2013): Hiro's 18, the sword that goes with each and four holsters, and
/// those of his friends Futo, Suzume and Kunoichi.
/// </summary>
/// <remarks>
/// (the author 2026-12-16: "can we import them into the inventory? we need too put the swords into sword. and some of them have
/// holsters".) THE PHONE GAME'S HIRO IS THIS GAME'S HIRO: the same 46 bones at the same places to the hundredth, mirrored. So
/// nothing is fitted; a sword hangs in his hand, and a holster on his back, exactly where his own do.
/// <para>
/// They are not in the player's own game, so they come out of a file beside the launcher, mobile/outfits.zip. Without it there
/// are none of these, and nothing says so. It is made by <c>mini ninjas mobile/tools/skins.py</c> out of the phone game, and
/// everything about the models that had to be worked out is written there.
/// </para>
/// <para>
/// ⚠ THE HEAD TIE (the author: "some of them have head tie others dont. can you figure that out urself?"): five heads have the two long
/// strips, knotted where Hiro's own ribbon is. Those wear HIS ribbon, the cloth the game moves, painted as theirs; the strips
/// are left off in the file. The others go without (<see cref="CharacterLook.NoTie"/>). The Sumo's and the Noble Bushi's short
/// knots are part of their heads.
/// </para>
/// <para>
/// HIS FRIENDS (the author 2026-12-16: "add the the friend skins for their respective character. like futo outfit for futo each"):
/// three outfits each, and they have this game's skeletons too. Futo is another model, with a hammer to go with each outfit.
/// Suzume and Kunoichi are this game's own models with fewer triangles, their pictures laid out the same: so this game's
/// models stay (they blink, the ponytail swings) and are only painted (<see cref="CharacterLook.Paint"/>). The first outfit of
/// those two is how they look here anyway, and so are their flute and spear: left out.
/// </para>
/// <para>⚠ Singleplayer only: the multiplayer items are the game's own (<see cref="SkinInventory.Items(string)"/>).</para>
/// </remarks>
public static class MobileOutfits
{
    /// <summary>Goes up when they come out different, here or in the file.</summary>
    public const string Made = "1";

    /// <summary>The key of the holster pick that is no holster.</summary>
    public const string NoHolster = "no_holster";

    static string Pack(string appDir) => Path.Combine(appDir, "mobile", "outfits.zip");
    /// <summary>Is the file there?</summary>
    public static bool Here(string appDir) => File.Exists(Pack(appDir));

    // the names are the phone game's own (an outfit goes by its body's), in its order
    static readonly (string Outfit, string Sword, string? Holster, bool Tie)[] Rows =
    [
        ("Training Outfit", "Training Katana", "Training Holster", true),
        ("Peasant's Outfit", "Peasant's Machete", null, false),
        ("Hermit's Robe", "Hermit's Staff", null, true),
        ("Tai Chi Outfit", "Tai Chi Taiji Sword", null, true),
        ("Sumo's Costume", "Sumo's Long Blade", null, false),
        ("Noble Bushi's Kimono", "Noble Wooden Katana", null, false),
        ("Gold Samurai Armour", "Gold Samurai Katana", "Gold Samurai Holster", false),
        ("Steel Samurai Armour", "Steel Giant Blade", null, false),
        ("Panda Warrior's Outfit", "Panda Warrior's Sword", null, true),
        ("Hitman's Suit", "Hitman's Blade", null, false),
        ("Just Cause Rico's Outfit", "Rico's Scorpio Blade", null, false),
        ("Adventurer's Costume", "Adventurer's Sword", "Adventurer's Holster", false),
        ("Kill Bob's Outfit", "Hanzo Sword", null, false),
        ("Mini Wizard's Uniform", "Mini Wizard's Wand", null, false),
        ("Punk's Outfit", "Punk's Paddle", null, false),
        ("Explorer's Costume", "Explorer's Machete", "Explorer's Holster", false),
        ("Luchador's Costume", "Luchador's Weapon", null, false),
        ("Fighter's Kimono", "Fighter's Weapon", null, true),
    ];

    const string Prefix = "mobile_";
    static string Number(string key) => key[Prefix.Length..];

    // "Super" and "Ultimate" are the phone game's own names for them
    static readonly (string Who, int Number, string Name, string? Paint)[] Friends =
    [
        ("futo", 0, "Mobile Futo", null), ("futo", 1, "Super Futo", null), ("futo", 2, "Ultimate Futo", null),
        ("suzume", 1, "Super Suzume", "Suzume"), ("suzume", 2, "Ultimate Suzume", "Suzume"),
        ("kunoichi", 1, "Super Kunoichi", "Kunoichi"), ("kunoichi", 2, "Ultimate Kunoichi", "Kunoichi"),
    ];

    public static CharacterLook[] Looks() =>
    [
        .. Rows.Select((r, i) => new CharacterLook($"{Prefix}{i:00}", "hiro", r.Outfit, "C01", "", NoTie: !r.Tie, Mobile: true)),
        .. Friends.Select(f => new CharacterLook($"{Prefix}{f.Who}_{f.Number}", f.Who, f.Name, "C01", "", Mobile: true, Paint: f.Paint)),
    ];

    public static WeaponLook[] Weapons() =>
    [
        .. Rows.Select((r, i) => new WeaponLook($"{Prefix}{i:00}", "hiro.weapon", "sword", r.Sword, "", [], 0, true, 1, default, Mobile: true)),
        .. Rows.Select((r, i) => (r, i)).Where(x => x.r.Holster is not null)
               .Select(x => new WeaponLook($"{Prefix}{x.i:00}", "hiro.holster", "holster", x.r.Holster!, "", [], 0, true, 1, default, Mobile: true)),
        .. Friends.Where(f => f.Who == "futo").Select(f => new WeaponLook($"{Prefix}futo_{f.Number}", "futo.weapon", "hammer", $"{f.Name}'s Hammer", "", [], 0, true, 1, default, Mobile: true)),
    ];

    // ── out of the file ─────────────────────────────────────────────────────────────────────

    static byte[] Bytes(ZipArchive z, string name)
    {
        using var s = (z.GetEntry(name) ?? throw new InvalidDataException($"mobile/outfits.zip has no {name}")).Open();
        using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
    }

    static int[] Triangles(ZipArchive z, string name)
    {
        var b = Bytes(z, name);
        return [.. Enumerable.Range(0, b.Length / 2).Select(i => (int)BitConverter.ToUInt16(b, i * 2))];
    }

    /// <summary>Where on Hiro's own picture his ribbon is (left, top, right, bottom), knot at the bottom.</summary>
    static readonly (float L, float T, float R, float B) Ribbon = (0.914f, 0.727f, 0.989f, 0.982f);

    /// <summary>One outfit that is a model: Hiro's, Futo's.</summary>
    /// <param name="bones">His bones in his own order.</param>
    /// <param name="his">His own picture, for his ribbon.</param>
    /// <param name="sheet">Their pictures on one sheet: the outfit's on the left three quarters, his own on the right.</param>
    public static (byte[] Points, int[] Triangles, Rgba Picture) Outfit(string appDir, string key, IReadOnlyList<string> bones, Rgba his, Action<Rgba, Rgba> sheet)
    {
        using var z = ZipFile.OpenRead(Pack(appDir));
        var n = Number(key);
        var names = JsonNode.Parse(Bytes(z, "outfits.json"))![n.StartsWith("futo", StringComparison.Ordinal) ? "futo_bones" : "bones"]!.AsArray().Select(x => x!.ToString()).ToArray();
        // (the same list in the same order in every level there is; counted over all the same)
        var map = names.Select(x => bones.ToList().IndexOf(x)).ToArray();
        var points = Bytes(z, n + ".points");
        for (int o = 24; o + 28 <= points.Length; o += 52)
            for (int k = 0; k < 4; k++)
                points[o + k] = map[points[o + k]] is var b and >= 0 ? (byte)b : throw new InvalidDataException($"this game's ninja has no bone called {names[points[o + k]]}");
        var picture = new Rgba(1024, 512);
        var body = Png.Decode(Bytes(z, n + ".png"));
        for (int y = 0; y < body.Height; y++) Array.Copy(body.Pixels, y * body.Width * 4, picture.Pixels, y * picture.Width * 4, body.Width * 4);
        if (z.GetEntry(n + ".tie.png") is not null) his = Tied(his, Png.Decode(Bytes(z, n + ".tie.png")));
        sheet(picture, his);
        return (points, Triangles(z, n + ".tris"), picture);
    }

    /// <summary>His picture with the ribbon painted as another tie (and a little around it, for when it is drawn small).</summary>
    static Rgba Tied(Rgba his, Rgba tie)
    {
        var o = new Rgba(his.Width, his.Height);
        his.Pixels.CopyTo(o.Pixels, 0);
        float l = Ribbon.L * his.Width, t = Ribbon.T * his.Height, w = (Ribbon.R - Ribbon.L) * his.Width, h = (Ribbon.B - Ribbon.T) * his.Height;
        for (int y = Math.Max(0, (int)(t - h * 0.06f)); y < Math.Min(his.Height, t + h * 1.06f); y++)
            for (int x = Math.Max(0, (int)(l - w * 0.18f)); x < Math.Min(his.Width, l + w * 1.15f); x++)
            {
                int u = Math.Clamp((int)((x + 0.5f - l) / w * tie.Width), 0, tie.Width - 1), v = Math.Clamp((int)((y + 0.5f - t) / h * tie.Height), 0, tie.Height - 1);
                Array.Copy(tie.Pixels, (v * tie.Width + u) * 4, o.Pixels, (y * his.Width + x) * 4, 4);
            }
        return o;
    }

    /// <summary>Suzume or Kunoichi in one of hers: the picture her model here wears.</summary>
    public static Rgba Painted(string appDir, string gamePath, CharacterLook look)
    {
        var own = ColourSkins.Stock(appDir, gamePath, look.Paint!);
        using var z = ZipFile.OpenRead(Pack(appDir));
        var img = Png.Decode(Bytes(z, Number(look.Key) + ".png")).Resize(own.Width, own.Height);
        if (look.Who == "kunoichi") Hers(img, own);
        return img;
    }

    /// <summary>
    /// What stays Kunoichi's own. ⚠ The phone game painted her eyes on her face: where this game's eyeballs find theirs it has
    /// cloth, and what shuts over them has an open eye on it. And her hair is cut into other pieces there (all black, in all
    /// three).
    /// </summary>
    static void Hers(Rgba img, Rgba own)
    {
        int w = img.Width, h = img.Height;
        static float In(float v, float lo, float hi, float soft) => Math.Clamp(Math.Min(v - lo, hi - v) / soft + 0.5f, 0, 1);
        // the lids in the colour her face has on this picture: what is around them on both
        Span<float> mine = stackalloc float[3], theirs = stackalloc float[3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                if (u is < 0.54f or > 0.65f || v is < 0.95f or > 0.97f && v is < 0.83f or > 0.84f) continue;
                int i = (y * w + x) * 4;
                if (img.Pixels[i] < 150 || own.Pixels[i] < 150) continue;
                for (int k = 0; k < 3; k++) { mine[k] += own.Pixels[i + k]; theirs[k] += img.Pixels[i + k]; }
            }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                int i = (y * w + x) * 4;
                bool eye = u is > 0.748f and < 0.877f && v < 0.262f;
                bool hair = (u < 0.256f && v < 0.53f || u is > 0.465f and < 0.55f && v < 0.33f) && Math.Max(own.Pixels[i], Math.Max(own.Pixels[i + 1], own.Pixels[i + 2])) < 85;
                float lid = eye || hair ? 1 : In(u, 0.537f, 0.655f, 0.01f) * In(v, 0.874f, 0.945f, 0.012f);
                if (lid <= 0) continue;
                for (int k = 0; k < 3; k++)
                {
                    float to = own.Pixels[i + k] * (eye || hair || mine[k] <= 0 ? 1 : theirs[k] / mine[k]);
                    img.Pixels[i + k] = (byte)Math.Clamp(img.Pixels[i + k] + (to - img.Pixels[i + k]) * lid, 0, 255);
                }
            }
    }

    static string PictureOf(WeaponLook look) => $"{Number(look.Key)}.{(look.Weapon == "hammer" ? "hammer" : "sword")}.png";

    /// <summary>One sword, holster or hammer.</summary>
    public static WeaponSkin Weapon(string appDir, WeaponLook look)
    {
        using var z = ZipFile.OpenRead(Pack(appDir));
        var n = $"{Number(look.Key)}.{look.Weapon}";
        return new WeaponSkin { Donor = [], Points = Bytes(z, n + ".points"), Triangles = Triangles(z, n + ".tris"), Picture = Png.Decode(Bytes(z, PictureOf(look))) };
    }

    /// <summary>
    /// For every Launch while the outfits are here: Hiro's own sword and holster and Futo's hammer with a picture of their own
    /// already, the game's as it is. ⚠ A thing can only be given one at a Launch (OwnItems), and without one a sword put on in the running game had its
    /// shape at once and its picture at the next Launch.
    /// </summary>
    public static string OwnPicture(string appDir, string gamePath, string slot)
    {
        var his = ColourSkins.Stock(appDir, gamePath, slot);
        var img = new Rgba(his.Width, his.Height);
        his.Pixels.CopyTo(img.Pixels, 0);
        // ⚠ one dot another: what everybody else's swords are drawn with must not be taken for it (a picture is known by what is in it)
        for (int k = 0; k < 3; k++) img.Pixels[k] = (byte)(img.Pixels[k] < 128 ? img.Pixels[k] + 64 : img.Pixels[k] - 64);
        var name = $"{(slot == "Hammer" ? "Futo" : "Hiro")}'s {slot.ToLowerInvariant()}";
        return CharacterSkins.ModFile(appDir, $"{name} as it is 1",
            new JsonObject { ["textures"] = new JsonArray(new JsonObject { ["slot"] = slot, ["file"] = "picture.png" }) },
            name, ("picture.png", Png.Encode(img)));
    }

    /// <summary>A mod with the weapon or the holster and its picture: they have one of their own, which only the ninja's is painted with.</summary>
    public static string ModFile(string appDir, WeaponLook look)
    {
        using var z = ZipFile.OpenRead(Pack(appDir));
        const string file = "picture.png";
        return CharacterSkins.ModFile(appDir, $"{look.Name} (mobile {Made}) 3",
            new JsonObject
            {
                ["weapons"] = new JsonObject { [look.Weapon] = look.Key },
                ["textures"] = new JsonArray(new JsonObject { ["slot"] = look.Weapon switch { "sword" => "Sword", "hammer" => "Hammer", _ => "Holster" }, ["file"] = file }),
            }, look.Name, (file, Bytes(z, PictureOf(look))));
    }
}
