using System.Text.RegularExpressions;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// What a game model is called. The game names the OBJECT a model hangs in ("Mushroom_Oyster",
/// "Sword_Samurai_01", "Cat"), and leaves the mesh itself as the artist's tool named it ("Ground",
/// "Object27", "Plane04").
/// </summary>
static class ModelNames
{
    static readonly Regex Generic = new(@"^(Ground|Prop|Object|Plane|Box|Cylinder|Mesh|Line|Group|Shape|Sphere|GeoSphere|Loft|Rectangle|Dummy|Circle|Cone|Tube|Torus|Capsule|Pyramid|Arc|Star|Ellipse|Text|Helix|Chamfer\w*|Extrude|Clone\w*|Default|Geom|polySurface|pCube|_+|\?)?[ _]?\d*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Whether a name says nothing ("Object27", "Ground").</summary>
    public static bool IsGeneric(string n) => Generic.IsMatch(Plain(n));

    /// <summary>Without the game's bookkeeping: the copy number, the "don't use" and "ML" marks.</summary>
    public static string Plain(string n)
    {
        n = n.Split('!')[^1].Split('#')[0];
        n = Regex.Replace(n, @"(_DONT_USE|_ForCutSeq|_ML)+$", "", RegexOptions.IgnoreCase);
        return n.Trim().Trim('_');
    }

    /// <summary>A place in the game (an include file, a level's area), not a thing.</summary>
    static bool IsPlace(string n) =>
        n.Length == 0 || n.Contains('/') || n.Contains(".zip", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(n, @"^(C\d\d|CUT|Cut|Squad|Group|CloneGroup|Locations?|Equipment|Weapon|Animals|Characters|Props?|Scenery|Backdrop|Root)(_|$)", RegexOptions.IgnoreCase);

    /// <summary>A material's name without its folder and its bookkeeping ("Locations/C03/Wood/Wood_Wall_04_Ninja_C03" → "Wood_Wall_04").</summary>
    public static string Material(string m)
    {
        var s = m.Split('/')[^1].Trim();
        for (int i = 0; i < 4; i++) s = Regex.Replace(s, @"(_WPN_LN|_WPN|_LN|_ALL|_ML|_Ninja|_[Cc]\d\d)$", "");
        return s;
    }

    /// <summary>The name of a model, from where it is used, what it is made of and its skeleton.</summary>
    public static string Title(IReadOnlyList<GameLevel.Use> uses, IReadOnlyList<string> materials, Character? c)
    {
        var own = uses.Select(u => Plain(u.Own)).Where(n => !IsGeneric(n)).ToList();
        var parents = uses.Where(u => !IsPlace(Plain(u.Parent)) && !IsGeneric(u.Parent)).Select(u => (Name: Plain(u.Parent), u.Kids, Own: Plain(u.Own))).ToList();
        if (c is not null)
        {
            // a skeleton is a thing of its own: its bones say which of the objects holding it is THE one
            // (the warlord holds a spear; the spear's bone is w_bone_spear_samurai)
            var words = Words(string.Join(' ', c.Bones.Skip(1).Take(c.Bones.Length > 10 ? 0 : 4).Select(b => b.Name)) + " " + string.Join(' ', materials.Select(Material)));
            var all = parents.Select(p => p.Name).Concat(own).ToList();
            if (all.Count > 0)
                return Known(all.GroupBy(n => n).OrderByDescending(g => Words(g.Key).Count(words.Contains)).ThenByDescending(g => g.Count()).ThenBy(g => g.Key.Length).First().Key, materials);
        }
        if (own.Count > 0) return Common(own);
        var few = parents.Where(p => p.Kids <= 12).ToList();
        if (few.Count > 0)
        {
            var g = few.GroupBy(p => p.Name).OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).First();
            return g.All(x => x.Kids <= 1) ? g.Key : g.First().Own is { Length: > 0 } o ? $"{g.Key} ({o})" : g.Key;
        }
        var mat = materials.Select(Material).FirstOrDefault(m => m.Length > 0);
        return mat ?? (uses.Count > 0 && uses[0].Own.Length > 0 ? Plain(uses[0].Own) : "Mesh");
    }

    static string Common(List<string> names) =>
        names.GroupBy(n => n).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;

    static HashSet<string> Words(string s) =>
        [.. Regex.Matches(s, @"[A-Z]?[a-z]+|[A-Z]+(?![a-z])").Select(m => m.Value.ToLowerInvariant()).Where(w => w.Length > 2 && w is not ("bone" or "ninja" or "all" or "wpn" or "enemy"))];

    /// <summary>The names players know, for the ones the files call something else.</summary>
    static string Known(string n, IReadOnlyList<string> materials)
    {
        bool Mat(string x) => materials.Any(m => m.Split('/')[^1].StartsWith(x, StringComparison.OrdinalIgnoreCase));
        if (Mat("Samurai_Small")) return "Samurai";
        if (Mat("Samurai_Mid")) return "Samurai captain";
        if (Mat("Samurai_Large")) return "Large samurai";
        if (Mat("Ninja01_All")) return "Hiro";
        if (Mat("EarthBoss")) return "Earthquake boss";
        if (Mat("NightBoss")) return "Night boss";
        if (Mat("WaterBoss")) return "Water boss";
        if (Mat("Snowboss")) return "Snow boss";
        if (Mat("PortalMonk")) return "Portal monk";
        if (Mat("Monk")) return "Monk";
        if (Mat("Assassin")) return "Assassin";
        if (Mat("Villager")) return "Villager";
        if (Mat("SnowMonkey")) return "Snow monkey";
        if (Mat("Kishu")) return "Kishu dog";
        if (Mat("Koi_Ancient")) return "Ancient koi";
        if (Mat("Koi_")) return "Koi";
        if (Mat("Bear_")) return "Bear";
        if (Mat("Ghost_")) return "Ghost";
        if (Mat("Tengu_Wanderer")) return "Tengu wanderer";
        if (Mat("Tengu2")) return "Tengu 2";
        if (materials.Any(m => m.EndsWith("/Tengu", StringComparison.OrdinalIgnoreCase))) return "Tengu";
        if (Mat("Fox_0")) return "Fox";
        if (Mat("Frog_")) return "Frog";
        if (materials.Any(m => m.EndsWith("/Master", StringComparison.OrdinalIgnoreCase))) return "Ninja Master";
        if (Mat("Warlord") && !n.Contains("Sword", StringComparison.OrdinalIgnoreCase)) return "Ashida (Warlord)";
        foreach (var (stem, label) in new[] { ("Futo_0", "Futo"), ("Suzume", "Suzume"), ("Tora", "Tora"), ("Kunoichi_01", "Kunoichi"), ("Sniper", "Shun") })
            if (Mat(stem)) return label;
        return n;
    }

    /// <summary>The looks' names, no two the same.</summary>
    public static List<string> Looks(string title, IReadOnlyList<(int Variant, string[] Materials)> looks)
    {
        var used = new HashSet<string>();
        bool apart = looks.Select(l => l.Materials.FirstOrDefault()).Distinct().Count() > 1;       // is it the material that tells them apart?
        return [.. looks.Select(l =>
        {
            var name = Look(title, l.Variant, looks.Count, l.Materials, apart);
            if (used.Add(name)) return name;
            int n = 2; while (!used.Add($"{name} {n}")) n++;
            return $"{name} {n}";
        })];
    }

    /// <summary>One look's name: "Rabbit (grey)", "Samurai (spear)", "Hiro (with hat)".</summary>
    /// <param name="materials">the look's materials, biggest piece first</param>
    static string Look(string title, int variant, int looks, IReadOnlyList<string> materials, bool apart)
    {
        bool Mat(string x) => materials.Any(m => m.StartsWith(x, StringComparison.OrdinalIgnoreCase));
        if (title == "Samurai")
            return variant switch { 1 => "Samurai (sword)", 2 => "Samurai (archer)", 3 => "Samurai (spear)", 5 => "Red samurai (sword)", 7 => "Red samurai (archer)", _ => $"Samurai ({variant})" };
        if (title is "Samurai captain" or "Large samurai") return Mat("Samurai_Mid_Red") || Mat("Samurai_Large_01_Red") ? $"{title} (red)" : $"{title} (blue)";
        if (title is "Hiro" or "Futo" or "Suzume" or "Tora" or "Kunoichi" or "Shun")
            return Mat("Hat_Boat") ? $"{title} (boat hat)" : Mat("Hat_01") ? $"{title} (with hat)" : $"{title} (no hat)";
        // (looked at, one by one: the files only number these)
        if (title == "Kishu dog") return variant switch { 1 => "Kishu dog (white)", 2 => "Kishu dog (red)", 3 => "Kishu dog (brown)", 4 => "Kishu dog (grey)", _ => $"Kishu dog ({variant})" };
        if (title == "Cat" && Mat("Cat_01")) return "Cat (white)";
        if (title == "Water boss") return variant switch { 1 => "Water boss (long legs)", 2 => "Water boss (shorter legs)", 3 => "Water boss (short legs)", _ => $"Water boss ({variant})" };
        if (looks <= 1 || !apart) return title;
        var main = Material(materials.FirstOrDefault() ?? "");
        var mine = Words(title);
        // one model that is several things (the bombs): its material is the better name
        if (title.Contains('_') && Words(main).Overlaps(mine)) return main;
        var squashed = title.Replace(" ", "");
        var rest = string.Join(' ', Regex.Matches(main, @"[A-Z]?[a-z]+|[A-Z]+(?![a-z])").Select(m => m.Value.ToLowerInvariant())
            .Where(w => !mine.Contains(w) && !squashed.Contains(w, StringComparison.OrdinalIgnoreCase)));
        rest = rest switch { "red black" => "red & black", "black white" => "black & white", _ => rest };
        return rest.Length > 0 ? $"{title} ({rest})" : $"{title} ({variant})";
    }

    /// <summary>Drawn by the game but never seen as part of the thing: engine shapes, the blob shadow, the hit flash, the hidden hat.</summary>
    public static bool Unseen(string material)
    {
        if (material.StartsWith("_Glacier/", StringComparison.Ordinal)) return true;
        var s = material.Split('/')[^1];
        return s is "Collision" or "Hat_Invisible" or "Bad" || s.Contains("Shadow_Test", StringComparison.OrdinalIgnoreCase) || s.Contains("HitGlow", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A copy of a body the game flashes or fades over it: the sneak and glow skins, Ashida fading out.</summary>
    public static bool FlashCopy(string material)
    {
        var s = material.Split('/')[^1];
        return s.EndsWith("_Glow", StringComparison.OrdinalIgnoreCase) || s.EndsWith("_Sneak", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("Sword_Ninja_INV", StringComparison.OrdinalIgnoreCase) || s.StartsWith("Magic_White_Surface", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(s, @"^Warlord_\d\d$");
    }
}
