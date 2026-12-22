using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace MiniNinjas.Mods;

/// <summary>
/// VANILLA ENHANCED's potions (the author 2026-12-21): each potion a look of its own. The Flask of Strong Ginseng yellow instead of
/// purple; the Samurai Healing Brew a sake gourd (hyōtan) with a wooden stopper, a double red cord at the waist with a knot
/// and a tassel, and a paper label with a red seal. And later that night ("now make a custom model for flask of strange
/// brew. model for burping postion. custom model for essence of fish. custom model for flask of arrow shield. custom model
/// for flask of unstable energy. custom model for flaming oil postion."):
/// <list type="bullet">
/// <item>the Flask of Strange Brew a crooked bottle, twisted and leaning, green and purple swirling in it, a purple
/// toadstool for a stopper;</item>
/// <item>the Burping Potion a fat green jug foaming over, the foam running down its side and its cork popping off;</item>
/// <item>the Essence of the Fish a koi standing on its tail, fins and eyes and a cork in its mouth;</item>
/// <item>the Flask of Arrow Shield a blue bottle with a red shield strapped to it, an arrow stuck in the shield, and an
/// arrowhead for a stopper;</item>
/// <item>the Flask of Unstable Energy a crystal full of lightning in an iron cage, with sparks for a stopper;</item>
/// <item>the Flaming Oil Potion a round flask of glowing orange oil, a rope at its neck and a flame on its cork.</item>
/// </list>
/// </summary>
/// <remarks>
/// ⚠ EVERY POTION IS ONE MODEL. All of them lie on the ground as the same flask, drawn with one picture (purple at the
/// bottom): changing it changed them all. So each one gets a model of its own first, with a material and a picture of its
/// own (<see cref="OwnItems"/>, one bit each); this file only says what they look like (<see cref="All"/>). Change what
/// comes out and <see cref="Version"/> must go up (it is in every level file's fingerprint that has them).
/// <para>
/// ⚠ A MODEL IS BUILT WHERE THE FLASK IS. The flask stands tilted 10 degrees in its own model, its bottom 22 units under the
/// point it is held by, and the model's own nodes (shared with the copy) say the same. Each model is built upright (bottom
/// at 0, +Y up, about as big as the flask: 32 tall, 12 round) and turned into that frame, worked out from the flask's own
/// points, so it lies and rolls as the flask did, and sits in the hand as it did (the overlay's native/drink.cpp puts the
/// drunk potion's own in the hand).
/// </para>
/// <para>
/// ⚠ THE GAME'S TRIANGLES TURN AGAINST THEIR NORMALS, and a triangle seen from behind is not drawn (<see cref="Shape"/>).
/// A thin thing (a fin, a feather) is therefore a flat closed solid, never one sheet.
/// </para>
/// </remarks>
public static class Potions
{
    public const int Version = 4;     // 4: the Flask of Speed's spare model; 3: six more potions of their own; 2: the brew's triangles wound the game's way (see Shape.Quad)
    public const string ModId = "Vanilla Enhanced";

    /// <summary>
    /// A potion of its own. <paramref name="Of"/>: the object whose "Ground" part is the potion lying in the world;
    /// <paramref name="Called"/>: what its picture is called; <paramref name="Model"/>: its own model (null: the flask's);
    /// <paramref name="Paint"/>: its picture, a color (0-255) for each (u, v) (null: the flask's own, made yellow);
    /// <paramref name="Image"/>: its picture ready made (over <paramref name="Paint"/>).
    /// <paramref name="Spare"/>: a model the level gets but nothing in it shows: <paramref name="Of"/>'s flask is copied
    /// and nothing moved onto the copy. The overlay finds it by its box (<see cref="SpareTag"/>) and puts it on the flask
    /// in the hand (native/drink.cpp): the Flask of Speed is no item lying anywhere, only drunk.
    /// </summary>
    public sealed record Look(int Bit, string Of, string Called, string Name, Func<Shape>? Model, Func<float, float, Vector3>? Paint,
                              Func<Rgba>? Image = null, bool Spare = false);

    /// <summary>
    /// ⚠ HOW THE OVERLAY KNOWS A SPARE MODEL: every number of its box (the group's +0x20..+0x34, lo x y z, hi x y z) is a
    /// whole number and this much (387/1024: exact in a float). The box is made a little bigger to be so; nothing else in
    /// a level has it. Change it here and in native/drink.cpp (TAG) together.
    /// </summary>
    public const float SpareTag = 0.3779296875f;

    /// <summary>
    /// Every potion of its own, in the order they are made in a level. ⚠ Nothing moved about and no name changed: a level
    /// made before has them so.
    /// </summary>
    public static readonly Look[] All =
    [
        new(OwnItems.Ginseng, "Flask_StrongGinger_01", "Own/Potion_StrongGinseng", "Flask of Strong Ginseng", null, null),
        new(OwnItems.Brew, "Flask_SamuraiHealing_01", "Own/Potion_SamuraiBrew", "Samurai Healing Brew", () => new Gourd(), BrewColor),
        new(OwnItems.StrangeBrew, "Flask_StrangeBrew_01", "Own/Potion_StrangeBrew", "Flask of Strange Brew", () => new Crooked(), StrangeColor),
        new(OwnItems.Burp, "Flask_Burp_01", "Own/Potion_Burp", "Burping Potion", () => new Jug(), BurpColor),
        new(OwnItems.Fish, "Flask_EssenceOfFish_01", "Own/Potion_Fish", "Essence of the Fish", () => new Koi(), FishColor),
        new(OwnItems.ArrowShield, "Flask_Shield_01", "Own/Potion_ArrowShield", "Flask of Arrow Shield", () => new Shielded(), ShieldColor),
        // (the game calls the Flask of Unstable Energy "BarkSkin" inside: ePotionBarkSkin, item 63)
        new(OwnItems.Unstable, "Flask_BarkSKin_01", "Own/Potion_UnstableEnergy", "Flask of Unstable Energy", () => new Crystal(), EnergyColor),
        new(OwnItems.FlamingOil, "Flask_FlamingOil_01", "Own/Potion_FlamingOil", "Flaming Oil Potion", () => new Flame(), OilColor),
        // the launcher's built-in Flask of Speed (the author 12-22 "make a custom model for flask of speed"): made in Blender
        // (scripts/python/blender/speed_flask.py), a spare beside the Healing Potion's flask, which every level has (the
        // game makes the flask in the hand from it)
        new(OwnItems.FlaskSpeed, "Flask_MajorHealing_01", "Own/Potion_FlaskOfSpeed", "Flask of Speed", () => new Made("speed_flask.obj"), null,
            () => Png.Decode(Resource("speed_flask.png")), Spare: true),
    ];

    /// <summary>The potion of that bit.</summary>
    public static Look Of(int bit) => All.First(l => l.Bit == bit);

    /// <summary>
    /// VANILLA ENHANCED as the launcher puts it in with the mods (first, so theirs go over it): every level of the game
    /// that has the five files has its potions made their own. Nothing is in it but which ones (<see cref="Ovr.Own"/>):
    /// what that makes is worked out from the level when it is written (<see cref="Zip.Rewrite"/>).
    /// </summary>
    public static ModOverrides Overrides(ArchiveInventory inv) => Overrides(inv, OwnItems.EnhancedBits, ModId);

    /// <summary>The potions of <paramref name="own"/> (Vanilla Enhanced's, the Flask of Speed's or both) put in, as one mod.</summary>
    public static ModOverrides Overrides(ArchiveInventory inv, int own, string modId)
    {
        var items = new Dictionary<OverrideKey, Ovr>();
        foreach (var rel in inv.Archives)
        {
            if (!rel.Contains("/Locations/", StringComparison.OrdinalIgnoreCase)) continue;
            List<string> names;
            try { using var z = ZipFile.OpenRead(Path.Combine(inv.Root, rel)); names = [.. z.Entries.Select(e => e.FullName)]; }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { continue; }
            var mine = OwnItems.PotionFiles.Select(end => names.FirstOrDefault(n => n.EndsWith(end, StringComparison.OrdinalIgnoreCase))).ToList();
            if (mine.Any(n => n is null)) continue;
            foreach (var n in mine) items[new OverrideKey(rel, n!)] = new Ovr(Array.Empty<Edit>(), modId) { Own = own & OwnItems.PotionBits };
        }
        return new ModOverrides { ModId = modId, Items = items };
    }

    // ── the yellow ───────────────────────────────────────────────────────────────────────────
    /// <summary>The flask's picture with its purple turned golden yellow; the grey neck stays.</summary>
    public static Rgba Yellow(Rgba src)
    {
        var o = new Rgba(src.Width, src.Height);
        src.Pixels.CopyTo(o.Pixels, 0);
        for (int i = 0; i < o.Pixels.Length; i += 4)
        {
            float r = o.Pixels[i] / 255f, g = o.Pixels[i + 1] / 255f, b = o.Pixels[i + 2] / 255f;
            var (h, s, v) = ToHsv(r, g, b);
            // (purple is hue 250-345 with a little colour in it; the greys of the neck have almost none)
            float wgt = (h is >= 250 and <= 345 ? 1 : 0) * Math.Clamp((s - 0.09f) / 0.08f, 0, 1);
            if (wgt <= 0) continue;
            // (and brighter: purple that dark turned yellow is olive)
            var (nr, ng, nb) = FromHsv(46 + (h - 290) * 0.12f, MathF.Min(0.85f, s * 2.3f), MathF.Min(1f, v * 1.55f));
            o.Pixels[i] = B(r + (nr - r) * wgt); o.Pixels[i + 1] = B(g + (ng - g) * wgt); o.Pixels[i + 2] = B(b + (nb - b) * wgt);
        }
        return o;
    }

    static byte B(float x) => (byte)Math.Clamp(MathF.Round(x * 255), 0, 255);

    static (float H, float S, float V) ToHsv(float r, float g, float b)
    {
        float mx = MathF.Max(r, MathF.Max(g, b)), mn = MathF.Min(r, MathF.Min(g, b)), d = mx - mn;
        float h = d == 0 ? 0 : mx == r ? 60 * ((g - b) / d % 6) : mx == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
        return (h, mx == 0 ? 0 : d / mx, mx);
    }

    static (float, float, float) FromHsv(float h, float s, float v)
    {
        h = (h % 360 + 360) % 360;
        float c = v * s, x = c * (1 - MathF.Abs(h / 60 % 2 - 1)), m = v - c;
        var (r, g, b) = h < 60 ? (c, x, 0f) : h < 120 ? (x, c, 0f) : h < 180 ? (0f, c, x) : h < 240 ? (0f, x, c) : h < 300 ? (x, 0f, c) : (c, 0f, x);
        return (r + m, g + m, b + m);
    }

    // ── the pictures ────────────────────────────────────────────────────────────────────────
    static readonly ConcurrentDictionary<int, Rgba> _pictures = new();

    /// <summary>A potion's own picture, 256 x 256 (made once).</summary>
    public static Rgba Picture(Look look) =>
        _pictures.GetOrAdd(look.Bit, _ => look.Image?.Invoke() ?? Paint(look.Paint ?? throw new ArgumentException(look.Name + " has no picture of its own"), 256));

    /// <summary>Does it have a picture of its own (painted or ready made)?</summary>
    public static bool OwnPicture(Look look) => look.Paint is not null || look.Image is not null;

    static byte[] Resource(string name)
    {
        using var s = typeof(Potions).Assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name + " is not in the launcher");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    static Rgba Paint(Func<float, float, Vector3> color, int size)
    {
        var img = new Rgba(size, size);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                // (4 x 4 samples a pixel: labels, seals and lightning are small)
                var acc = Vector3.Zero;
                for (int j = 0; j < 4; j++)
                    for (int i = 0; i < 4; i++) acc += color((x + (i + .5f) / 4) / size, (y + (j + .5f) / 4) / size);
                acc /= 16;
                int o = (y * size + x) * 4;
                img.Pixels[o] = (byte)Math.Clamp(acc.X, 0, 255);
                img.Pixels[o + 1] = (byte)Math.Clamp(acc.Y, 0, 255);
                img.Pixels[o + 2] = (byte)Math.Clamp(acc.Z, 0, 255);
                img.Pixels[o + 3] = 255;
            }
        return img;
    }

    static float Hash(int a, int b, int seed)
    {
        uint h = (uint)(a * 374761393 + b * 668265263 + seed * 1442695041);
        h = (h ^ h >> 13) * 1274126177;
        return ((h ^ h >> 16) & 0xffff) / 65535f;
    }

    static float Noise(float x, float y, int seed)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float fx = x - xi, fy = y - yi;
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        return (Hash(xi, yi, seed) * (1 - fx) + Hash(xi + 1, yi, seed) * fx) * (1 - fy) + (Hash(xi, yi + 1, seed) * (1 - fx) + Hash(xi + 1, yi + 1, seed) * fx) * fy;
    }

    /// <summary>Noise that goes round: <paramref name="u"/> 0..1 the way round, <paramref name="n"/> cells round it.</summary>
    static float RoundNoise(float u, float v, int n, int seed)
    {
        float x = Frac(u) * n, y = v;
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float fx = x - xi, fy = y - yi;
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        int x0 = xi % n, x1 = (xi + 1) % n;
        return (Hash(x0, yi, seed) * (1 - fx) + Hash(x1, yi, seed) * fx) * (1 - fy) + (Hash(x0, yi + 1, seed) * (1 - fx) + Hash(x1, yi + 1, seed) * fx) * fy;
    }

    /// <summary>
    /// Dots scattered over a grid that goes round (<paramref name="n"/> cells round, some cells have none): how far
    /// (<paramref name="u"/>, <paramref name="y"/>) is from the nearest, in its own size (below 1: on it), and a number of it.
    /// </summary>
    static (float D, float Id) Dots(float u, float y, int n, int seed, float chance)
    {
        float x = Frac(u) * n;
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float best = 99, id = 0;
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int cx = xi + dx, cy = yi + dy, hx = ((cx % n) + n) % n;
                if (Hash(hx, cy, seed) > chance) continue;
                float px = cx + 0.2f + 0.6f * Hash(hx, cy, seed + 1), py = cy + 0.2f + 0.6f * Hash(hx, cy, seed + 2);
                float size = 0.14f + 0.24f * Hash(hx, cy, seed + 3);
                float d = MathF.Sqrt(Sq(x - px) + Sq(y - py)) / size;
                if (d < best) { best = d; id = Hash(hx, cy, seed + 4); }
            }
        return (best, id);
    }

    static float Frac(float x) => x - MathF.Floor(x);
    static float Sq(float x) => x * x;
    static float Smooth(float a, float b, float x) { float t = Math.Clamp((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }
    /// <summary>How far round from <paramref name="at"/> (both 0..1 the way round), -0.5..0.5.</summary>
    static float Off(float u, float at) => Frac(u - at + 0.5f) - 0.5f;
    static Vector3 C(float r, float g, float b) => new(r, g, b);
    static Vector3 Mix(Vector3 a, Vector3 b, float t) => Vector3.Lerp(a, b, Math.Clamp(t, 0, 1));

    /// <summary>Glass: two soft bright streaks down it, where the light would be.</summary>
    static Vector3 Glassy(Vector3 c, float u)
    {
        float hl = 0.42f * MathF.Exp(-Sq(Off(u, 0.14f) / 0.028f)) + 0.25f * MathF.Exp(-Sq(Off(u, 0.205f) / 0.01f));
        return Mix(c, C(250, 252, 255), hl);
    }

    /// <summary>Wood, its grain running along <paramref name="t"/>.</summary>
    static Vector3 Wood(float u, float t, Vector3 c) => c * (0.8f + 0.3f * RoundNoise(u, t * 3, 40, 11));

    /// <summary>Cork: light brown, speckled.</summary>
    static Vector3 Cork(float u, float t) => C(200, 156, 104) * (0.82f + 0.22f * RoundNoise(u, t * 18, 60, 12)) * (Dots(u, t * 22, 70, 13, 0.6f).D < 1 ? 0.78f : 1f);

    /// <summary>A twisted rope, <paramref name="c"/> its color.</summary>
    static Vector3 Rope(float u, float t, Vector3 c)
    {
        float s = Frac(u * 128 / 4.5f + t * 2.2f);
        return c * (0.62f + 0.38f * MathF.Sin(s * MathF.PI)) + C(12, 6, 3);
    }

    /// <summary>Where <paramref name="v"/> is in a band [a, b] of the picture, 0..1 (the bands are laid out top to bottom).</summary>
    static float In(float v, float a, float b) => Math.Clamp((v - a) / (b - a), 0, 1);

    // ── the gourd's picture (the Samurai Healing Brew) ───────────────────────────────────────
    // bands of the picture, top to bottom (V): the gourd, the cord, the tassel, the stopper
    const float SkinTop = 0.012f, SkinBot = 0.612f, CordTop = 0.637f, CordBot = 0.738f, TasTop = 0.762f, TasBot = 0.863f, WoodTop = 0.887f, WoodBot = 0.988f;

    static Vector3 BrewColor(float u, float v)
    {
        Vector3 c;
        if (v < (SkinBot + CordTop) / 2)
        {
            // the gourd: amber, darker to the bottom, with fibres running down it
            float t = Math.Clamp((v - SkinTop) / (SkinBot - SkinTop), 0, 1);       // 0 = the lip, 1 = the bottom
            var top = new Vector3(176, 116, 52); var mid = new Vector3(214, 160, 82); var bot = new Vector3(156, 98, 44);
            c = t < 0.45f ? Vector3.Lerp(top, mid, MathF.Min(1, t / 0.2f)) : Vector3.Lerp(mid, bot, MathF.Pow((t - 0.45f) / 0.55f, 1.6f));
            float fib = Noise(u * 64, v * 6, 3) * 0.6f + Noise(u * 128, v * 10, 4) * 0.4f;
            float mot = Noise(u * 10, v * 8, 5);
            c *= 0.9f + fib * 0.14f + (mot - 0.5f) * 0.12f;
            if (t < 0.035f) c = Vector3.Lerp(c, new Vector3(92, 56, 28), 0.7f);
            // the paper label on the lower bulb: a red seal with a white cross, and a line of writing under it
            float lu = (u - 0.25f) / 0.075f, lv = (t - 0.69f) / 0.115f;
            if (MathF.Abs(lu) < 1 && MathF.Abs(lv) < 1)
            {
                var paper = new Vector3(236, 226, 196) * (0.94f + Noise(u * 90, v * 90, 9) * 0.08f);
                if (MathF.Max(MathF.Abs(lu), MathF.Abs(lv)) > 0.86f) paper *= 0.86f;
                float sx = lu, sy = (lv + 0.48f) * 1.35f, d = MathF.Sqrt(sx * sx + sy * sy);
                if (d < 0.44f) paper = new Vector3(184, 34, 30);
                if (d < 0.44f && (MathF.Abs(sx) < 0.07f && MathF.Abs(sy) < 0.26f || MathF.Abs(sy) < 0.07f && MathF.Abs(sx) < 0.26f)) paper = new Vector3(236, 206, 190);
                var ink = new Vector3(34, 26, 22);
                if (MathF.Abs(lu + (lv - 0.1f) * 0.05f) < 0.09f && lv > 0.08f && lv < 0.8f) paper = ink;
                if (MathF.Abs(lv - 0.28f + lu * 0.06f) < 0.055f && MathF.Abs(lu) < 0.46f) paper = ink;
                if (MathF.Abs(lv - 0.58f + lu * 0.06f) < 0.05f && lu > -0.4f && lu < 0.36f) paper = ink;
                c = paper;
            }
        }
        else if (v < (CordBot + TasTop) / 2)
        {
            // twisted red rope
            float s = (u * 128 / 4.5f + (v - CordTop) / (CordBot - CordTop) * 2.2f) % 1f;
            c = new Vector3(196, 38, 32) * (0.62f + 0.38f * MathF.Sin(s * MathF.PI)) + new Vector3(18, 4, 2);
        }
        else if (v < (TasBot + WoodTop) / 2)
        {
            // the tassel's threads, a gold band where it is tied
            float t = Math.Clamp((v - TasTop) / (TasBot - TasTop), 0, 1);
            c = new Vector3(200, 40, 34) * (0.75f + 0.25f * Noise(u * 128 / 1.5f, 0.5f, 7)) * (1 - t * 0.25f);
            if (t < 0.2f) c = new Vector3(222, 176, 68) * (0.85f + 0.15f * Noise(u * 40, v * 40, 8));
        }
        else
        {
            // the wooden stopper
            float t = Math.Clamp((v - WoodTop) / (WoodBot - WoodTop), 0, 1);
            c = new Vector3(118, 78, 44) * (0.8f + 0.3f * Noise(u * 128 / 3f, t * 3, 11));
            if (t < 0.2f) c *= 0.85f;
        }
        return c;
    }

    // ── the Flask of Strange Brew's picture ─────────────────────────────────────────────────
    // the glass, the toadstool's stem, its cap
    const float StGlass0 = 0.012f, StGlass1 = 0.600f, StStem0 = 0.640f, StStem1 = 0.740f, StCap0 = 0.780f, StCap1 = 0.988f;

    static Vector3 StrangeColor(float u, float v)
    {
        if (v < (StGlass1 + StStem0) / 2)
        {
            float t = In(v, StGlass0, StGlass1);                 // 0 = the top, 1 = the bottom
            Vector3 c;
            if (t < 0.035f) c = C(52, 62, 58);                   // the lip, inside
            else if (t < 0.29f) c = C(150, 178, 160) * (0.88f + 0.14f * RoundNoise(u, t * 6, 12, 41));    // the empty neck: pale green glass
            else
            {
                // green and purple swirling, darker to the bottom, with bubbles rising
                float w = RoundNoise(u, t * 5, 7, 42);
                float swirl = 0.5f + 0.5f * MathF.Sin(MathF.Tau * 5 * u + 11 * t + 3.2f * w);
                c = Mix(C(84, 196, 78), C(146, 52, 186), Smooth(0.25f, 0.75f, swirl));
                c *= 1 - 0.28f * Smooth(0.55f, 1f, t);
                if (t < 0.32f) c = Mix(c, C(200, 255, 170), 0.6f);  // the top of the brew
                var (d, id) = Dots(u, t * 12, 24, 43, 0.45f);
                if (d < 1) c = Mix(c, id < 0.5f ? C(230, 255, 160) : C(240, 190, 255), d > 0.7f ? 0.85f : 0.35f);
            }
            return Glassy(c, u);
        }
        if (v < (StStem1 + StCap0) / 2)
        {
            // the toadstool's stem: creamy, ribbed
            float t = In(v, StStem0, StStem1);
            return C(236, 226, 200) * (0.86f + 0.1f * MathF.Abs(MathF.Sin(MathF.PI * u * 24)) + 0.06f * Noise(u * 30, t * 8, 44)) * (1 - 0.15f * t);
        }
        {
            // its cap: purple with white spots on top, pale gills under it
            float t = In(v, StCap0, StCap1);                     // 0 = the top, ~0.55 = the edge, 1 = under the middle
            if (t > 0.6f) return C(232, 206, 222) * (0.78f + 0.22f * MathF.Abs(MathF.Sin(MathF.PI * u * 36)));
            var c = Mix(C(128, 26, 120), C(196, 64, 176), t / 0.55f);
            var (d, _) = Dots(u, t * 5, 7, 45, 0.85f);
            if (d < 1 && t < 0.54f) c = C(246, 240, 232) * (d > 0.8f ? 0.9f : 1f);
            return c;
        }
    }

    // ── the Burping Potion's picture ────────────────────────────────────────────────────────
    const float BuGlass0 = 0.012f, BuGlass1 = 0.580f, BuFoam0 = 0.620f, BuFoam1 = 0.800f, BuCork0 = 0.840f, BuCork1 = 0.988f;
    static readonly (float X, float Y, float R)[] Bubbles = [(-0.34f, -0.25f, 0.24f), (0.2f, -0.42f, 0.17f), (0.28f, 0.02f, 0.12f)];

    static Vector3 BurpColor(float u, float v)
    {
        if (v < (BuGlass1 + BuFoam0) / 2)
        {
            float t = In(v, BuGlass0, BuGlass1);
            // a paper label: three bubbles drawn on it and a wavy line under them
            float lu = (u - 0.27f) / 0.08f, lv = (t - 0.66f) / 0.13f;
            if (MathF.Abs(lu) < 1 && MathF.Abs(lv) < 1)
            {
                var paper = C(236, 228, 198) * (0.94f + 0.08f * Noise(u * 90, v * 90, 53));
                if (MathF.Max(MathF.Abs(lu), MathF.Abs(lv)) > 0.86f) paper *= 0.86f;
                var ink = C(56, 104, 34);
                foreach (var (bx, by, br) in Bubbles)
                    if (MathF.Abs(MathF.Sqrt(Sq(lu - bx) + Sq(lv - by)) - br) < 0.06f) paper = ink;
                if (MathF.Abs(lv - 0.55f - 0.08f * MathF.Sin(lu * 9)) < 0.05f && MathF.Abs(lu) < 0.6f) paper = ink;
                return paper;
            }
            // fizzy yellow-green, darker to the bottom, full of bubbles
            var c = Mix(C(186, 224, 78), C(108, 154, 36), Smooth(0.2f, 1f, t));
            c *= 0.92f + 0.12f * RoundNoise(u, t * 6, 9, 51);
            var (d, id) = Dots(u, t * 11, 20, 52, 0.7f);
            if (d < 1) c = d > 0.72f ? Mix(c, C(240, 255, 200), 0.75f) : Mix(c, C(214, 240, 130), 0.35f + 0.2f * id);
            return Glassy(c, u);
        }
        if (v < (BuFoam1 + BuCork0) / 2)
        {
            float t = In(v, BuFoam0, BuFoam1);
            return Mix(C(244, 246, 228), C(220, 236, 186), RoundNoise(u, t * 4, 6, 54) * 0.7f) * (0.93f + 0.07f * Noise(u * 40, t * 20, 55));
        }
        return Cork(u, In(v, BuCork0, BuCork1));
    }

    // ── the Essence of the Fish's picture ───────────────────────────────────────────────────
    const float FiBody0 = 0.012f, FiBody1 = 0.580f, FiFin0 = 0.620f, FiFin1 = 0.790f, FiEye0 = 0.810f, FiEye1 = 0.870f, FiCork0 = 0.890f, FiCork1 = 0.988f;

    static Vector3 FishColor(float u, float v)
    {
        if (v < (FiBody1 + FiFin0) / 2)
        {
            float t = In(v, FiBody0, FiBody1);                    // 0 = the mouth, 1 = the tail
            if (t < 0.045f) return C(232, 138, 126);              // the lips
            float back = MathF.Sin(MathF.Tau * u);                // 1 = its back, -1 = its belly
            // a koi: cream, with orange-red patches, most on its back and its head
            float patch = RoundNoise(u, t * 4, 5, 61) * 0.7f + RoundNoise(u, t * 9, 11, 62) * 0.3f + 0.22f * back + 0.25f * (1 - Smooth(0.1f, 0.3f, t));
            var c = Mix(C(246, 240, 226), C(234, 92, 36), Smooth(0.6f, 0.66f, patch));
            c = Mix(c, C(252, 248, 238), 0.55f * MathF.Max(0, -back));
            // its scales: rows of arcs
            if (t > 0.2f)
            {
                float sx = Frac(u) * 26, sy = t * 20;
                if (((int)MathF.Floor(sy) & 1) == 1) sx += 0.5f;
                float fx = Frac(sx) - 0.5f, fy = Frac(sy);
                float d = MathF.Sqrt(fx * fx + Sq(fy + 0.15f));
                if (MathF.Abs(d - 0.62f) < 0.07f) c *= 0.84f;
            }
            return Glassy(c, u);
        }
        if (v < (FiFin1 + FiEye0) / 2)
        {
            // fins: orange to white at the edge, rays along them
            float t = In(v, FiFin0, FiFin1);
            var c = Mix(C(244, 120, 50), C(252, 208, 160), MathF.Abs(t - 0.5f) * 2);
            return c * (0.82f + 0.18f * MathF.Abs(MathF.Sin(MathF.PI * u * 18)));
        }
        if (v < (FiEye1 + FiCork0) / 2)
        {
            // an eye, looking out both ways round it (the inner half is in its head)
            float t = In(v, FiEye0, FiEye1);
            float o0 = Off(u, 0), o1 = Off(u, 0.5f), du = (MathF.Abs(o0) < MathF.Abs(o1) ? o0 : o1) * MathF.Tau, dt = (t - 0.5f) * MathF.PI;
            float d = MathF.Sqrt(du * du + dt * dt);
            if (MathF.Sqrt(Sq(du - 0.18f) + Sq(dt - 0.2f)) < 0.13f) return C(255, 255, 255);
            if (d < 0.5f) return C(18, 16, 22);
            if (d < 0.78f) return C(232, 182, 48);
            return C(244, 244, 238);
        }
        return Cork(u, In(v, FiCork0, FiCork1));
    }

    // ── the Flask of Arrow Shield's picture ─────────────────────────────────────────────────
    const float ShGlass0 = 0.012f, ShGlass1 = 0.500f, ShShield0 = 0.520f, ShShield1 = 0.720f, ShGold0 = 0.740f, ShGold1 = 0.785f,
                ShSteel0 = 0.795f, ShSteel1 = 0.840f, ShWood0 = 0.860f, ShWood1 = 0.920f, ShFeather0 = 0.940f, ShFeather1 = 0.988f;

    static Vector3 ShieldColor(float u, float v)
    {
        if (v < (ShGlass1 + ShShield0) / 2)
        {
            float t = In(v, ShGlass0, ShGlass1);
            Vector3 c;
            if (t < 0.035f) c = C(40, 52, 70);
            else if (t < 0.3f) c = C(172, 194, 214) * (0.9f + 0.1f * RoundNoise(u, t * 5, 10, 71));
            else
            {
                // deep blue, silver flecks in it
                c = Mix(C(70, 132, 212), C(30, 66, 150), Smooth(0.3f, 1f, t)) * (0.92f + 0.12f * RoundNoise(u, t * 7, 9, 72));
                if (t < 0.33f) c = Mix(c, C(190, 220, 250), 0.5f);
                var (d, _) = Dots(u, t * 14, 28, 73, 0.5f);
                if (d < 0.55f) c = C(226, 232, 244);
            }
            return Glassy(c, u);
        }
        if (v < (ShShield1 + ShGold0) / 2)
        {
            float t = In(v, ShShield0, ShShield1);                 // 0 = the middle of its face, 0.5 = its edge, 1 = its back
            if (t > 0.5f) return C(96, 64, 40) * (0.85f + 0.2f * Noise(u * 30, t * 30, 74));
            float r = t / 0.5f, a = MathF.Tau * u;
            if (r > 0.84f) return C(214, 170, 72);
            var c = C(188, 38, 34) * (0.92f + 0.1f * Noise(u * 20, t * 20, 75));
            // the crest: a white ring, three white dots in it
            if (MathF.Abs(r - 0.6f) < 0.05f) c = C(246, 240, 226);
            float px = r * MathF.Cos(a), py = r * MathF.Sin(a);
            for (int k = 0; k < 3; k++)
            {
                float ak = MathF.Tau * k / 3 + 0.5f;
                if (MathF.Sqrt(Sq(px - 0.34f * MathF.Cos(ak)) + Sq(py - 0.34f * MathF.Sin(ak))) < 0.12f) c = C(246, 240, 226);
            }
            return c;
        }
        if (v < (ShGold1 + ShSteel0) / 2) return C(218, 174, 70) * (0.85f + 0.25f * Noise(u * 40, v * 200, 76));
        if (v < (ShSteel1 + ShWood0) / 2) return C(182, 188, 198) * (0.8f + 0.3f * Noise(u * 30, v * 160, 77));
        if (v < (ShWood1 + ShFeather0) / 2) return Wood(u, In(v, ShWood0, ShWood1), C(156, 104, 58));
        {
            // a feather: red at its ends, white, its barbs
            float t = In(v, ShFeather0, ShFeather1);
            var c = t < 0.3f || t > 0.92f ? C(196, 40, 34) : C(244, 240, 230);
            return c * (0.88f + 0.12f * MathF.Abs(MathF.Sin(MathF.PI * u * 30)));
        }
    }

    // ── the Flask of Unstable Energy's picture ──────────────────────────────────────────────
    const float EnCrystal0 = 0.012f, EnCrystal1 = 0.620f, EnMetal0 = 0.660f, EnMetal1 = 0.840f, EnSpark0 = 0.860f, EnSpark1 = 0.988f;

    static Vector3 EnergyColor(float u, float v)
    {
        if (v < (EnCrystal1 + EnMetal0) / 2)
        {
            float t = In(v, EnCrystal0, EnCrystal1);
            // violet crystal, glowing blue-white in the middle
            var c = t < 0.45f ? Mix(C(116, 58, 204), C(84, 196, 244), t / 0.45f) : Mix(C(84, 196, 244), C(66, 28, 150), (t - 0.45f) / 0.55f);
            c = Mix(c, C(214, 244, 255), 0.4f * MathF.Exp(-Sq((t - 0.45f) / 0.16f)));
            // lightning running down it
            if (t > 0.06f && t < 0.96f)
                for (int k = 0; k < 5; k++)
                {
                    float z = t * 7 + k * 1.37f, zig = MathF.Abs(Frac(z) - 0.5f) * 2 - 0.5f;
                    float x = k / 5f + 0.07f + 0.045f * zig + 0.01f * MathF.Sin(t * 40 + k);
                    float d = MathF.Abs(Off(u, x));
                    if (d < 0.007f) c = C(255, 252, 214);
                    else c = Mix(c, C(255, 236, 110), 0.7f * MathF.Exp(-Sq(d / 0.022f)));
                }
            // cracks
            if (MathF.Abs(RoundNoise(u, t * 9, 16, 81) - 0.5f) < 0.012f) c *= 0.55f;
            // its edges (six faces round)
            float f = Frac(u * 6), edge = MathF.Min(f, 1 - f);
            if (edge < 0.03f) c = Mix(c * 0.7f, C(236, 230, 255), edge < 0.008f ? 0.5f : 0);
            return c;
        }
        if (v < (EnMetal1 + EnSpark0) / 2)
        {
            // dark iron, a little bronze
            float t = In(v, EnMetal0, EnMetal1);
            return C(122, 94, 60) * (0.75f + 0.35f * RoundNoise(u, t * 12, 30, 82));
        }
        {
            // a spark: white-yellow at its point, orange where it starts
            float t = In(v, EnSpark0, EnSpark1);
            return t < 0.4f ? Mix(C(255, 252, 214), C(255, 204, 64), t / 0.4f) : Mix(C(255, 204, 64), C(240, 118, 30), (t - 0.4f) / 0.6f);
        }
    }

    // ── the Flaming Oil Potion's picture ────────────────────────────────────────────────────
    const float OiGlass0 = 0.012f, OiGlass1 = 0.560f, OiRope0 = 0.600f, OiRope1 = 0.700f, OiCork0 = 0.720f, OiCork1 = 0.780f, OiFlame0 = 0.800f, OiFlame1 = 0.988f;

    static Vector3 OilColor(float u, float v)
    {
        if (v < (OiGlass1 + OiRope0) / 2)
        {
            float t = In(v, OiGlass0, OiGlass1);
            // a black label, a flame on it
            float lu = (u - 0.25f) / 0.085f, lv = (t - 0.67f) / 0.15f;
            if (MathF.Abs(lu) + MathF.Abs(lv) < 1)
            {
                if (MathF.Abs(lu) + MathF.Abs(lv) > 0.88f) return C(226, 150, 50);
                // (a drop of flame: round at the bottom, a point at the top; v grows down)
                float fy = lv + 0.15f;
                float half = fy > 0 ? MathF.Sqrt(MathF.Max(0, 0.34f * 0.34f - fy * fy)) : 0.34f * MathF.Max(0, 1 + fy / 0.62f);
                if (MathF.Abs(lu) < half) return MathF.Abs(lu) < half * 0.45f && fy > -0.25f ? C(255, 224, 96) : C(250, 104, 28);
                return C(30, 24, 24);
            }
            Vector3 c;
            if (t < 0.035f) c = C(50, 36, 32);
            else if (t < 0.33f) c = C(104, 86, 82) * (0.9f + 0.12f * RoundNoise(u, t * 5, 10, 91));     // smoky glass
            else
            {
                // glowing orange oil, red to the bottom, swirling, embers in it
                c = Mix(C(255, 156, 36), C(196, 46, 18), Smooth(0.35f, 1f, t));
                c *= 0.86f + 0.14f * MathF.Sin(MathF.Tau * 3 * u + 8 * t + 2.5f * RoundNoise(u, t * 4, 6, 92));
                if (t < 0.37f) c = C(255, 206, 100);
                var (d, _) = Dots(u, t * 13, 24, 93, 0.4f);
                if (d < 0.6f) c = C(255, 236, 140);
            }
            return Glassy(c, u);
        }
        if (v < (OiRope1 + OiCork0) / 2) return Rope(u, In(v, OiRope0, OiRope1), C(82, 54, 34));
        if (v < (OiCork1 + OiFlame0) / 2) return Cork(u, In(v, OiCork0, OiCork1));
        {
            // the flame: red at its tips, orange, yellow down at the cork
            float t = In(v, OiFlame0, OiFlame1);                  // 0 = its point, 1 = where it sits
            var c = t < 0.35f ? Mix(C(236, 62, 22), C(255, 142, 32), t / 0.35f) : Mix(C(255, 142, 32), C(255, 232, 112), (t - 0.35f) / 0.65f);
            return c * (0.9f + 0.1f * MathF.Sin(MathF.Tau * 3 * u + 6 * t));
        }
    }

    // ── the models ──────────────────────────────────────────────────────────────────────────
    /// <summary>A potion's own model as the flask's model would hold it: its points (V40), its triangles and the box round it.</summary>
    /// <param name="flask">The flask's own points (V40), to stand the model where it stood.</param>
    public static (byte[] Points, List<int> Triangles, Vector3 Lo, Vector3 Hi) Model(Look look, ReadOnlySpan<byte> flask)
    {
        var frame = FlaskFrame(flask);
        var g = (look.Model ?? throw new ArgumentException(look.Name + " has no model of its own"))();
        var (tan, bin) = Frames(g);
        var outp = new byte[g.P.Count * 40];
        var lo = new Vector3(float.MaxValue); var hi = -lo;
        for (int i = 0; i < g.P.Count; i++)
        {
            int o = i * 40;
            var p = Vector3.Transform(g.P[i], frame);
            lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o), p.X);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 4), p.Y);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 8), p.Z);
            Pack(Vector3.TransformNormal(g.N[i], frame), outp, o + 12);
            byte shade = (byte)Math.Clamp(MathF.Round(g.Shade[i] * 255), 0, 255);
            outp[o + 16] = outp[o + 17] = outp[o + 18] = shade; outp[o + 19] = 0xff;
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 20), g.T[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(outp.AsSpan(o + 24), g.T[i].Y);
            Pack(Vector3.TransformNormal(tan[i], frame), outp, o + 28);
            Pack(Vector3.TransformNormal(bin[i], frame), outp, o + 32);
            outp[o + 36] = outp[o + 37] = outp[o + 38] = outp[o + 39] = 0xcd;
        }
        return (outp, g.Tri, lo, hi);
    }

    /// <summary>
    /// A direction as the game's points keep it (D3DCOLOR): byte 0 = z, 1 = y, 2 = x, each (v + 1) x 127.5.
    /// ⚠ Read off the flask itself: its bottom's normal is (126, 0, 104) = straight down its tilted axis.
    /// </summary>
    static void Pack(Vector3 n, byte[] to, int o)
    {
        n = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
        static byte E(float v) => (byte)Math.Clamp(MathF.Round((v + 1) * 127.5f), 0, 255);
        to[o] = E(n.Z); to[o + 1] = E(n.Y); to[o + 2] = E(n.X); to[o + 3] = 0;
    }

    /// <summary>Where the flask stands in its model: upright (+Y) to its axis, its bottom to the origin.</summary>
    static Matrix4x4 FlaskFrame(ReadOnlySpan<byte> v)
    {
        int n = v.Length / 40;
        if (n < 8) throw new InvalidDataException("the flask has too few points");
        var pts = new Vector3[n];
        for (int i = 0; i < n; i++)
            pts[i] = new(BinaryPrimitives.ReadSingleLittleEndian(v[(i * 40)..]), BinaryPrimitives.ReadSingleLittleEndian(v[(i * 40 + 4)..]), BinaryPrimitives.ReadSingleLittleEndian(v[(i * 40 + 8)..]));
        var m = Vector3.Zero;
        foreach (var p in pts) m += p;
        m /= n;
        float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        foreach (var p in pts) { var d = p - m; xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z; yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z; }
        // the long axis (a flask is round about it)
        var ax = Vector3.Normalize(new Vector3(1, 1.3f, 0.7f));
        for (int i = 0; i < 100; i++) ax = Vector3.Normalize(new(xx * ax.X + xy * ax.Y + xz * ax.Z, xy * ax.X + yy * ax.Y + yz * ax.Z, xz * ax.X + yz * ax.Y + zz * ax.Z));
        float lo = float.MaxValue, hi = float.MinValue, rLo = 0, rHi = 0;
        foreach (var p in pts) { float s = Vector3.Dot(p - m, ax); lo = MathF.Min(lo, s); hi = MathF.Max(hi, s); }
        // the neck is the thin end
        foreach (var p in pts)
        {
            float s = Vector3.Dot(p - m, ax), r = (p - m - ax * s).Length();
            if (s > hi - 3) rHi = MathF.Max(rHi, r);
            if (s < lo + 3) rLo = MathF.Max(rLo, r);
        }
        if (rHi > rLo) { ax = -ax; (lo, hi) = (-hi, -lo); }
        var axis = Vector3.Cross(Vector3.UnitY, ax);
        var turn = axis.LengthSquared() < 1e-10f ? Matrix4x4.Identity
                 : Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.UnitY, ax), -1, 1)));
        return turn * Matrix4x4.CreateTranslation(m + ax * lo);
    }

    /// <summary>Each point's tangent (along U) and binormal (along V), from the triangles.</summary>
    static (Vector3[] T, Vector3[] B) Frames(Shape g)
    {
        var t = new Vector3[g.P.Count]; var b = new Vector3[g.P.Count];
        for (int i = 0; i + 2 < g.Tri.Count; i += 3)
        {
            int i0 = g.Tri[i], i1 = g.Tri[i + 1], i2 = g.Tri[i + 2];
            var e1 = g.P[i1] - g.P[i0]; var e2 = g.P[i2] - g.P[i0];
            var d1 = g.T[i1] - g.T[i0]; var d2 = g.T[i2] - g.T[i0];
            float det = d1.X * d2.Y - d2.X * d1.Y;
            if (MathF.Abs(det) < 1e-12f) continue;
            float r = 1 / det;
            var tu = (e1 * d2.Y - e2 * d1.Y) * r; var tv = (e2 * d1.X - e1 * d2.X) * r;
            t[i0] += tu; t[i1] += tu; t[i2] += tu;
            b[i0] += tv; b[i1] += tv; b[i2] += tv;
        }
        for (int i = 0; i < t.Length; i++)
        {
            var n = g.N[i];
            var tt = t[i] - n * Vector3.Dot(n, t[i]);
            tt = tt.LengthSquared() > 1e-12f ? Vector3.Normalize(tt) : g.Tan[i];
            var bb = b[i] - n * Vector3.Dot(n, b[i]) - tt * Vector3.Dot(tt, b[i]);
            bb = bb.LengthSquared() > 1e-12f ? Vector3.Normalize(bb) : Vector3.Cross(n, tt);
            t[i] = tt; b[i] = bb;
        }
        return (t, b);
    }

    /// <summary>A model being built: its points (with normal, picture place, tangent and shade) and its triangles.</summary>
    /// <remarks>
    /// ⚠ THE GAME'S TRIANGLES TURN AGAINST THEIR NORMALS: (b - a) x (c - a) points INTO the model (all 108 of the stock
    /// flask's do), and the game does not draw a triangle seen from its other side. Wound the other way (Version 1), the
    /// brew's near side was not drawn and its far inside showed through (the author 12-21: "halfway seefrouh ... the closes side
    /// is invisiable"). So every triangle is wound here by the outside its points' normals say (<see cref="Quad"/>), and the
    /// normals must point out.
    /// <para>
    /// The ways round: <c>s</c> 0..1 goes round an axis the way X turns to Z about +Y, <c>t</c> 0..1 runs from the top
    /// down; then (dP/ds) x (dP/dt) points out (<see cref="Revolve"/>).
    /// </para>
    /// </remarks>
    public abstract class Shape
    {
        public readonly List<Vector3> P = [], N = [], Tan = [];
        public readonly List<Vector2> T = [];
        public readonly List<float> Shade = [];
        public readonly List<int> Tri = [];

        protected int Add(Vector3 p, Vector3 n, Vector2 uv, Vector3 tan, float shade)
        {
            P.Add(p); N.Add(n.LengthSquared() > 1e-24f ? Vector3.Normalize(n) : Vector3.UnitY); T.Add(uv); Tan.Add(tan); Shade.Add(shade);
            return P.Count - 1;
        }

        /// <summary>Two directions square to <paramref name="axis"/> and to each other, (u, axis, w) turned as (x, y, z).</summary>
        protected static (Vector3 U, Vector3 W) Basis(Vector3 axis, Vector3? along = null)
        {
            var u = along ?? (MathF.Abs(axis.Z) < 0.9f ? Vector3.Cross(axis, Vector3.UnitZ) : Vector3.Cross(axis, Vector3.UnitX));
            u = Vector3.Normalize(u - axis * Vector3.Dot(u, axis));
            return (u, Vector3.Cross(u, axis));
        }

        /// <summary>How far from the axis an outline (top down) is at the height <paramref name="h"/>.</summary>
        protected static float Radius((float H, float R)[] prof, float h)
        {
            for (int i = 0; i + 1 < prof.Length; i++)
            {
                var (h0, r0) = prof[i]; var (h1, r1) = prof[i + 1];
                if (h <= MathF.Max(h0, h1) && h >= MathF.Min(h0, h1) && MathF.Abs(h0 - h1) > 1e-6f) return r0 + (r1 - r0) * (h - h0) / (h1 - h0);
            }
            return 0;
        }

        /// <summary>An outline made smooth through its points (Catmull-Rom, <paramref name="steps"/> to a piece; 1 = as it is).</summary>
        static List<(float H, float R)> Dense((float H, float R)[] prof, int steps)
        {
            if (steps <= 1) return [.. prof];
            var o = new List<(float H, float R)>();
            for (int i = 0; i + 1 < prof.Length; i++)
            {
                var p0 = prof[Math.Max(0, i - 1)]; var p1 = prof[i]; var p2 = prof[i + 1]; var p3 = prof[Math.Min(prof.Length - 1, i + 2)];
                for (int k = 0; k < steps; k++)
                {
                    float t = k / (float)steps, t2 = t * t, t3 = t2 * t;
                    float Cr(float a, float b, float c, float d) => 0.5f * (2 * b + (-a + c) * t + (2 * a - 5 * b + 4 * c - d) * t2 + (-a + 3 * b - 3 * c + d) * t3);
                    o.Add((Cr(p0.H, p1.H, p2.H, p3.H), MathF.Max(0, Cr(p0.R, p1.R, p2.R, p3.R))));
                }
            }
            o.Add(prof[^1]);
            return o;
        }

        /// <summary>
        /// A body round an axis: <paramref name="prof"/> its outline from the top down, (height along the axis from
        /// <paramref name="at"/>, how far out). <paramref name="scale"/>(s, h) makes it more or less far out round it (lobes,
        /// a flat side), <paramref name="bend"/>(h) moves it sideways (a leaning neck). Normals from the body itself.
        /// The picture: u = s x <paramref name="uRepeat"/>, v from <paramref name="vA"/> at the top to <paramref name="vB"/>.
        /// </summary>
        protected void Revolve(Vector3 at, Vector3 axis, (float H, float R)[] prof, int around, float vA, float vB, int smooth = 4,
                               Func<float, float, float>? scale = null, Func<float, Vector3>? bend = null, Func<float, float, float>? shade = null,
                               Vector3? u = null, float uRepeat = 1)
        {
            axis = Vector3.Normalize(axis);
            var (U, W) = Basis(axis, u);
            var pts = Dense(prof, smooth);
            var len = new float[pts.Count];
            for (int i = 1; i < pts.Count; i++) len[i] = len[i - 1] + MathF.Sqrt(Sq(pts[i].H - pts[i - 1].H) + Sq(pts[i].R - pts[i - 1].R));
            float total = len[^1];
            if (total <= 0) return;
            (float H, float R) Along(float t)
            {
                float d = Math.Clamp(t, 0, 1) * total;
                int i = 1;
                while (i < pts.Count - 1 && len[i] < d) i++;
                float k = len[i] > len[i - 1] ? (d - len[i - 1]) / (len[i] - len[i - 1]) : 0;
                return (pts[i - 1].H + (pts[i].H - pts[i - 1].H) * k, pts[i - 1].R + (pts[i].R - pts[i - 1].R) * k);
            }
            Vector3 F(float s, float t)
            {
                var (h, r) = Along(t);
                float a = MathF.Tau * s;
                if (scale is not null) r *= scale(Frac(s), h);
                return at + axis * h + (U * MathF.Cos(a) + W * MathF.Sin(a)) * r + (bend?.Invoke(h) ?? Vector3.Zero);
            }
            int b0 = P.Count;
            const float e = 1e-3f;
            for (int j = 0; j < pts.Count; j++)
            {
                float t = len[j] / total;
                // (at a pole the ring round it is a point: look just beside it)
                float tc = Math.Clamp(t, 2 * e, 1 - 2 * e);
                for (int i = 0; i <= around; i++)
                {
                    float s = i / (float)around;
                    var ds = F(s + e, tc) - F(s - e, tc);
                    var dt = F(s, tc + e) - F(s, tc - e);
                    Add(F(s, t), Vector3.Cross(ds, dt), new(s * uRepeat, vA + (vB - vA) * t), ds, shade?.Invoke(s, t) ?? 1f);
                }
            }
            for (int j = 0; j + 1 < pts.Count; j++)
                for (int i = 0; i < around; i++)
                {
                    int a = b0 + j * (around + 1) + i;
                    Quad(a, a + 1, a + around + 2, a + around + 1);
                }
        }

        /// <summary>
        /// A body round an axis with flat faces (a crystal, an arrowhead): <paramref name="sides"/> faces round, the outline
        /// straight from point to point, each face its own normal. <paramref name="flat"/> squeezes it on one side.
        /// </summary>
        protected void Facets(Vector3 at, Vector3 axis, (float H, float R)[] prof, int sides, float vA, float vB, float flat = 1, float turn = 0)
        {
            axis = Vector3.Normalize(axis);
            var (U, W) = Basis(axis);
            var len = new float[prof.Length];
            for (int i = 1; i < prof.Length; i++) len[i] = len[i - 1] + MathF.Sqrt(Sq(prof[i].H - prof[i - 1].H) + Sq(prof[i].R - prof[i - 1].R));
            Vector3 Corner(int k, int j)
            {
                float a = MathF.Tau * k / sides + turn;
                return at + axis * prof[j].H + (U * MathF.Cos(a) + W * MathF.Sin(a) * flat) * prof[j].R;
            }
            for (int j = 0; j + 1 < prof.Length; j++)
                for (int k = 0; k < sides; k++)
                {
                    Vector3 a = Corner(k, j), b = Corner(k + 1, j), c = Corner(k + 1, j + 1), d = Corner(k, j + 1);
                    var n = Vector3.Cross(c - a, d - b);
                    if (n.LengthSquared() < 1e-12f) continue;
                    float v0 = vA + (vB - vA) * len[j] / len[^1], v1 = vA + (vB - vA) * len[j + 1] / len[^1], u0 = k / (float)sides, u1 = (k + 1) / (float)sides;
                    var tan = b - a;
                    int i0 = Add(a, n, new(u0, v0), tan, 1), i1 = Add(b, n, new(u1, v0), tan, 1), i2 = Add(c, n, new(u1, v1), tan, 1), i3 = Add(d, n, new(u0, v1), tan, 1);
                    Quad(i0, i1, i2, i3, n);
                }
        }

        /// <summary>
        /// A squashed ball: <paramref name="ra"/> along <paramref name="u"/>, <paramref name="rb"/> along
        /// <paramref name="axis"/>, <paramref name="rc"/> along the third way. A fin, a shield, a feather.
        /// </summary>
        protected void Ellipsoid(Vector3 c, Vector3 axis, Vector3 u, float ra, float rb, float rc, float vA, float vB, int around = 18, int rows = 10, float uRepeat = 1)
        {
            var prof = new (float H, float R)[rows + 1];
            for (int j = 0; j <= rows; j++) { float f = MathF.PI * j / rows; prof[j] = (rb * MathF.Cos(f), MathF.Sin(f)); }
            Revolve(c, axis, prof, around, vA, vB, smooth: 1, u: u, uRepeat: uRepeat,
                    scale: (s, _) => { float a = MathF.Tau * s; return 1 / MathF.Sqrt(Sq(MathF.Cos(a) / ra) + Sq(MathF.Sin(a) / rc)); });
        }

        /// <summary>A ring (a cord, a band) round <paramref name="axis"/>, <paramref name="big"/> to the middle of its tube.</summary>
        protected void Ring(Vector3 center, Vector3 axis, float big, float minor, float vA, float vB, float uRepeat = 7f, int along = 28, int cross = 8)
        {
            axis = Vector3.Normalize(axis);
            var (U, W) = Basis(axis);
            int b0 = P.Count;
            for (int i = 0; i <= along; i++)
            {
                float a = i / (float)along * MathF.Tau;
                var er = U * MathF.Cos(a) + W * MathF.Sin(a); var et = -U * MathF.Sin(a) + W * MathF.Cos(a);
                for (int j = 0; j <= cross; j++)
                {
                    float b = j / (float)cross * MathF.Tau;
                    var n = er * MathF.Cos(b) + axis * MathF.Sin(b);
                    Add(er * big + center + n * minor, n, new(i / (float)along * uRepeat, vA + (vB - vA) * j / cross), et, 1f);
                }
            }
            Grid(b0, along, cross);
        }

        protected void Ball(Vector3 c, float rad, float vA, float vB, float uRepeat = 2f, int along = 10, int cross = 8)
        {
            int b0 = P.Count;
            for (int i = 0; i <= along; i++)
            {
                float a = i / (float)along * MathF.Tau;
                for (int j = 0; j <= cross; j++)
                {
                    float b = -MathF.PI / 2 + j / (float)cross * MathF.PI;
                    var n = new Vector3(MathF.Cos(a) * MathF.Cos(b), MathF.Sin(b), MathF.Sin(a) * MathF.Cos(b));
                    Add(c + n * rad, n, new(i / (float)along * uRepeat, vA + (vB - vA) * j / cross), new(-MathF.Sin(a), 0, MathF.Cos(a)), 1f);
                }
            }
            Grid(b0, along, cross);
        }

        /// <summary>A round tube along a path lying in the plane square to <paramref name="side"/>.</summary>
        protected void Tube(List<(Vector3 C, float Rad)> path, Vector3 side, float vA, float vB, float uRepeat, bool caps)
        {
            const int cross = 8;
            int b0 = P.Count;
            var lens = new float[path.Count];
            for (int i = 1; i < path.Count; i++) lens[i] = lens[i - 1] + Vector3.Distance(path[i].C, path[i - 1].C);
            for (int i = 0; i < path.Count; i++)
            {
                var t = Vector3.Normalize(path[Math.Min(path.Count - 1, i + 1)].C - path[Math.Max(0, i - 1)].C);
                var nn = Vector3.Normalize(Vector3.Cross(side, t));
                for (int j = 0; j <= cross; j++)
                {
                    float b = j / (float)cross * MathF.Tau;
                    var n = nn * MathF.Cos(b) + side * MathF.Sin(b);
                    Add(path[i].C + n * path[i].Rad, n, new(j / (float)cross * uRepeat, vA + (vB - vA) * lens[i] / lens[^1]), t, 1f);
                }
            }
            Grid(b0, path.Count - 1, cross);
            if (!caps) return;
            var (c, rad) = path[^1];
            var dir = Vector3.Normalize(path[^1].C - path[^2].C);
            var nn2 = Vector3.Normalize(Vector3.Cross(side, dir));
            int mid = Add(c + dir * rad * 0.15f, dir, new(0.5f, vB), side, 0.85f);
            int r0 = P.Count;
            for (int j = 0; j <= cross; j++)
            {
                float b = j / (float)cross * MathF.Tau;
                Add(c + (nn2 * MathF.Cos(b) + side * MathF.Sin(b)) * rad, dir, new(j / (float)cross, vB - 0.01f), side, 0.85f);
            }
            for (int j = 0; j < cross; j++) Face(mid, r0 + j, r0 + j + 1);
        }

        protected void Grid(int b0, int along, int cross)
        {
            for (int i = 0; i < along; i++)
                for (int j = 0; j < cross; j++)
                {
                    int a = b0 + i * (cross + 1) + j;
                    Quad(a, a + cross + 1, a + cross + 2, a + 1);
                }
        }

        /// <summary>Two triangles, wound the GAME's way round the points' normals (or <paramref name="outward"/>).</summary>
        protected void Quad(int a, int b, int c, int d, Vector3? outward = null)
        {
            var n = Vector3.Cross(P[b] - P[a], P[c] - P[a]);
            if (n.LengthSquared() < 1e-12f) n = Vector3.Cross(P[c] - P[a], P[d] - P[a]);
            if (Vector3.Dot(n, outward ?? N[a] + N[b] + N[c] + N[d]) > 0) Tri.AddRange([a, c, b, a, d, c]);
            else Tri.AddRange([a, b, c, a, c, d]);
        }

        protected void Face(int a, int b, int c)
        {
            var n = Vector3.Cross(P[b] - P[a], P[c] - P[a]);
            if (Vector3.Dot(n, N[a] + N[b] + N[c]) > 0) Tri.AddRange([a, c, b]); else Tri.AddRange([a, b, c]);
        }
    }

    // ── a model made elsewhere (Blender) ─────────────────────────────────────────────────────
    /// <summary>
    /// A model carried in the launcher as an .obj in the game's model space (bottom at 0, +Y up, like the others; z
    /// already turned over for the game), its picture place v from the top, a normal on every point. Only triangles.
    /// Its triangles are wound here the game's way (<see cref="Shape.Face"/>), whatever way the file has them.
    /// </summary>
    sealed class Made : Shape
    {
        public Made(string resource)
        {
            var text = Encoding.UTF8.GetString(Resource(resource));
            List<Vector3> v = [], n = [];
            List<Vector2> t = [];
            var at = new Dictionary<(int, int, int), int>();
            static float F(string s) => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
            foreach (var raw in text.Split('\n'))
            {
                var w = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (w.Length == 0) continue;
                switch (w[0])
                {
                    case "v": v.Add(new(F(w[1]), F(w[2]), F(w[3]))); break;
                    case "vt": t.Add(new(F(w[1]), F(w[2]))); break;
                    case "vn": n.Add(new(F(w[1]), F(w[2]), F(w[3]))); break;
                    case "f" when w.Length == 4:
                        var c = new int[3];
                        for (int k = 0; k < 3; k++)
                        {
                            var ix = w[k + 1].Split('/');
                            var key = (int.Parse(ix[0]) - 1, int.Parse(ix[1]) - 1, int.Parse(ix[2]) - 1);
                            if (!at.TryGetValue(key, out c[k]))
                                at[key] = c[k] = Add(v[key.Item1], n[key.Item3], t[key.Item2], Basis(Vector3.Normalize(n[key.Item3])).U, 1f);
                        }
                        Face(c[0], c[1], c[2]);
                        break;
                }
            }
            if (Tri.Count == 0) throw new InvalidDataException(resource + " has no triangles");
        }
    }

    // ── the Samurai Healing Brew: a sake gourd ──────────────────────────────────────────────
    /// <summary>The gourd upright: bottom at 0, +Y up, 33 units tall like the flask.</summary>
    sealed class Gourd : Shape
    {
        const int Around = 20;

        // (height, radius) from the lip down: the upper bulb, the waist, the lower bulb
        static readonly (float H, float R)[] Body =
        [
            (28.7f, 2.55f), (28.6f, 2.95f), (28.1f, 2.95f), (27.4f, 2.7f), (26.5f, 3.15f), (25.3f, 4.6f), (24.0f, 6.2f), (22.6f, 7.05f), (21.4f, 7.15f), (20.1f, 6.5f),
            (18.9f, 5.2f), (17.9f, 4.45f), (17.0f, 4.35f), (16.1f, 4.7f), (15.0f, 6.1f), (13.5f, 8.3f), (11.6f, 10.0f), (9.4f, 10.95f), (7.2f, 11.05f), (5.0f, 10.5f),
            (3.1f, 9.2f), (1.6f, 7.2f), (0.6f, 4.6f), (0.1f, 2.0f), (0f, 0f),
        ];
        static readonly (float H, float R)[] Stopper = [(27.0f, 2.35f), (28.9f, 2.6f), (29.3f, 3.05f), (31.5f, 3.3f), (32.3f, 3.05f), (32.75f, 2.3f), (32.9f, 1.1f), (32.92f, 0f)];
        static readonly float[] Sides = [-0.5f, 0.5f];

        static float BodyR(float h)
        {
            for (int i = 0; i + 1 < Body.Length; i++)
            {
                var (h0, r0) = Body[i]; var (h1, r1) = Body[i + 1];
                if (h <= h0 && h >= h1) return r1 + (r0 - r1) * (h - h1) / (h0 - h1);
            }
            return 0;
        }

        public Gourd()
        {
            Lathe(Body, SkinTop, SkinBot, wood: false);
            Lathe(Stopper, WoodBot, WoodTop, wood: true);
            CordRing(16.45f, 0.72f);
            CordRing(17.85f, 0.72f);
            // the knot, two ends of the cord and the tassel hang on the side away from the label
            float th = MathF.PI * 1.5f;
            var er = new Vector3(MathF.Cos(th), 0, MathF.Sin(th)); var et = new Vector3(-MathF.Sin(th), 0, MathF.Cos(th));
            Ball(er * (BodyR(17.15f) + 1.05f) + Vector3.UnitY * 17.15f, 1.05f, CordTop, CordBot);
            foreach (float side in Sides)
            {
                var path = new List<(Vector3, float)>();
                for (float h = 16.6f; h >= 12.2f; h -= 0.55f) path.Add((er * (BodyR(h) + 0.62f) + et * side * (1 - (16.6f - h) / 7f) + Vector3.UnitY * h, 0.46f));
                Tube(path, et, CordTop, CordBot, 3f, caps: false);
            }
            var tassel = new List<(Vector3, float)>();
            ReadOnlySpan<float> tr = [0.75f, 1.0f, 1.15f, 1.3f, 1.42f, 1.5f, 1.55f, 1.5f];
            for (int i = 0; i < tr.Length; i++) { float h = 12.6f - i * 0.72f; tassel.Add((er * (BodyR(h) + tr[i] + 0.05f) + Vector3.UnitY * h, tr[i])); }
            Tube(tassel, et, TasTop, TasBot, 1f, caps: true);
        }

        void CordRing(float h, float minor) => Ring(Vector3.UnitY * h, Vector3.UnitY, BodyR(h) + minor * 0.55f, minor, CordTop, CordBot);

        void Lathe((float H, float R)[] prof, float vA, float vB, bool wood)
        {
            var len = new float[prof.Length];
            for (int i = 1; i < prof.Length; i++) len[i] = len[i - 1] + MathF.Sqrt(Sq(prof[i].H - prof[i - 1].H) + Sq(prof[i].R - prof[i - 1].R));
            int b0 = P.Count;
            for (int i = 0; i < prof.Length; i++)
            {
                var (h, r) = prof[i];
                var (hp, rp) = prof[Math.Max(0, i - 1)]; var (hn, rn) = prof[Math.Min(prof.Length - 1, i + 1)];
                // outward, square to the profile
                float nr = -(hn - hp), nh = rn - rp, l = MathF.Sqrt(nr * nr + nh * nh);
                nr /= l; nh /= l;
                if (r < 1e-3f) { nr = 0; nh = MathF.Sign(2 * h - hp - hn); }
                float v = vA + (vB - vA) * len[i] / len[^1], shade = 1f;
                if (!wood)
                {
                    if (h > 27.0f) shade = i <= 1 ? 0.55f : 0.8f;             // the lip, the inside of the neck
                    if (MathF.Abs(h - 17.15f) < 1.6f) shade = 0.72f;         // under the cord
                    if (h < 1.0f) shade = 0.8f;
                }
                for (int k = 0; k <= Around; k++)
                {
                    float a = k / (float)Around * MathF.Tau;
                    var er = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)); var et = new Vector3(-MathF.Sin(a), 0, MathF.Cos(a));
                    Add(er * r + Vector3.UnitY * h, er * nr + Vector3.UnitY * nh, new(k / (float)Around, v), et, shade);
                }
            }
            // ⚠ WOUND BY THE PIECE OF OUTLINE, NOT BY THE POINTS' NORMALS: where the outline turns back (a step under the
            // stopper), one ring's normals point down and the next one's up, their sum says nothing, and half the band was
            // wound inside out (20 triangles, 12-21).
            for (int i = 0; i + 1 < prof.Length; i++)
            {
                float sr = -(prof[i + 1].H - prof[i].H), sh = prof[i + 1].R - prof[i].R;
                for (int k = 0; k < Around; k++)
                {
                    int a = b0 + i * (Around + 1) + k;
                    float m = (k + 0.5f) / Around * MathF.Tau;
                    Quad(a, a + 1, a + Around + 2, a + Around + 1, new Vector3(MathF.Cos(m) * sr, sh, MathF.Sin(m) * sr));
                }
            }
        }
    }

    // ── the Flask of Strange Brew: crooked and twisted, a toadstool for a stopper ───────────
    sealed class Crooked : Shape
    {
        static readonly (float H, float R)[] Body =
        [
            (24.6f, 0f), (24.6f, 2.95f), (24.0f, 3.1f), (23.3f, 2.45f), (21.0f, 2.25f), (18.5f, 2.6f), (16.5f, 3.9f), (14.5f, 6.3f),
            (12.0f, 8.7f), (9.0f, 10.1f), (6.0f, 10.3f), (3.2f, 9.1f), (1.2f, 6.5f), (0.25f, 3.0f), (0f, 0f),
        ];
        // (how far its neck leans over)
        static float Lean(float h) => h > 14 ? 0.028f * Sq(h - 14) : 0;

        public Crooked()
        {
            // five lobes twisting round it, gone at the neck and the bottom
            Revolve(Vector3.Zero, Vector3.UnitY, Body, 30, StGlass0, StGlass1,
                    scale: (s, h) => 1 + 0.11f * Smooth(1.5f, 4f, h) * (1 - Smooth(13f, 17f, h)) * MathF.Cos(MathF.Tau * 5 * s + 0.42f * h),
                    bend: h => new Vector3(Lean(h), 0, 0));
            var top = new Vector3(Lean(24.6f), 24.2f, 0);
            Revolve(top, Vector3.UnitY, [(3.6f, 1.5f), (0.8f, 1.9f), (0f, 2.1f), (0f, 0f)], 16, StStem0, StStem1, smooth: 1);
            Revolve(top + new Vector3(0, 3.4f, 0), Vector3.UnitY,
                    [(4.2f, 0f), (4.0f, 1.6f), (3.4f, 3.0f), (2.3f, 4.0f), (1.0f, 4.45f), (0f, 4.3f), (-0.3f, 3.4f), (-0.2f, 1.6f), (0f, 0f)], 22, StCap0, StCap1, smooth: 3);
        }
    }

    // ── the Burping Potion: a fat jug, foaming over ─────────────────────────────────────────
    sealed class Jug : Shape
    {
        static readonly (float H, float R)[] Body =
        [
            (21.3f, 0f), (21.4f, 3.3f), (21.6f, 4.1f), (21.0f, 4.45f), (20.0f, 4.05f), (18.8f, 4.3f), (17.0f, 6.9f), (14.5f, 9.8f),
            (11.5f, 11.4f), (8.0f, 11.6f), (4.5f, 10.4f), (1.8f, 7.6f), (0.4f, 4.0f), (0f, 0f),
        ];
        static readonly (float H, float R)[] Drips = [(19.6f, 1.35f), (17.4f, 1.1f), (15.2f, 0.9f), (13.4f, 0.7f)];

        public Jug()
        {
            Revolve(Vector3.Zero, Vector3.UnitY, Body, 30, BuGlass0, BuGlass1);
            // the foam over the lip
            Ball(new(0, 22.4f, 0), 2.9f, BuFoam0, BuFoam1, 2f, 14, 10);
            for (int k = 0; k < 7; k++)
            {
                float a = k / 7f * MathF.Tau + 0.3f, r = 1.55f + 0.45f * (k * 37 % 5) / 4f;
                Ball(new(MathF.Cos(a) * 3.3f, 21.9f + 0.5f * (k * 13 % 3) / 2f, MathF.Sin(a) * 3.3f), r, BuFoam0, BuFoam1);
            }
            Ball(new(-1.2f, 24.4f, 0.9f), 1.7f, BuFoam0, BuFoam1);
            Ball(new(1.4f, 24.0f, -1.1f), 1.4f, BuFoam0, BuFoam1);
            // ... and running down its side
            float a0 = MathF.PI * 1.25f;
            var er = new Vector3(MathF.Cos(a0), 0, MathF.Sin(a0));
            foreach (var (h, r) in Drips) Ball(er * (Radius(Body, h) + r * 0.45f) + Vector3.UnitY * h, r, BuFoam0, BuFoam1);
            // its cork, popping off
            var axis = Vector3.Normalize(new Vector3(MathF.Sin(0.45f), MathF.Cos(0.45f), 0.15f));
            Revolve(new Vector3(0.6f, 25.0f, 0.2f), axis, [(4.0f, 0f), (4.0f, 2.05f), (3.6f, 2.3f), (0.4f, 2.1f), (0f, 1.85f), (0f, 0f)], 16, BuCork0, BuCork1, smooth: 1);
        }
    }

    // ── the Essence of the Fish: a koi standing on its tail ─────────────────────────────────
    sealed class Koi : Shape
    {
        static readonly (float H, float R)[] Body =
        [
            (27.5f, 0f), (27.5f, 2.3f), (27.1f, 2.9f), (26.2f, 3.3f), (25.0f, 4.7f), (23.0f, 6.6f), (20.5f, 8.1f), (17.0f, 8.8f),
            (13.5f, 8.2f), (10.0f, 6.3f), (7.2f, 4.0f), (5.4f, 2.7f), (4.2f, 2.4f), (3.6f, 0f),
        ];
        static readonly float[] Sides = [-1f, 1f];
        // side to side it is flat, and round at the mouth (the cork is)
        static float Flat(float h) => 0.68f + 0.32f * Smooth(24.5f, 26.8f, h);
        static float Across(float s, float h) { float a = MathF.Tau * s; return 1 / MathF.Sqrt(Sq(MathF.Cos(a) / Flat(h)) + Sq(MathF.Sin(a))); }

        public Koi()
        {
            Revolve(Vector3.Zero, Vector3.UnitY, Body, 30, FiBody0, FiBody1, scale: Across);
            // its tail, two lobes from the root of it out and down: what it stands on
            var root = new Vector3(0, 5.2f, 0);
            foreach (float side in Sides)
            {
                var tip = new Vector3(0, 0.6f, side * 6.4f);
                Ellipsoid((root + tip) / 2, root - tip, Vector3.UnitX, 0.8f, 4.2f, 1.9f, FiFin0, FiFin1);
            }
            // a fin on its back (+z), swept down, and one at each side
            Ellipsoid(new Vector3(0, 15.0f, 8.6f), new Vector3(0, 1, 0.35f), Vector3.UnitX, 0.7f, 5.2f, 2.4f, FiFin0, FiFin1);
            foreach (float side in Sides)
                Ellipsoid(new Vector3(side * 5.9f, 16.0f, -3.5f), new Vector3(side, -0.8f, -0.3f), new Vector3(0, 0.3f, -0.95f), 0.5f, 2.6f, 1.4f, FiFin0, FiFin1);
            // its eyes
            foreach (float side in Sides) Ball(new Vector3(side * 4.6f, 23.0f, 2.6f), 1.5f, FiEye0, FiEye1, 1f, 16, 12);
            // its lips, and a cork in its mouth
            Ring(new Vector3(0, 27.0f, 0), Vector3.UnitY, 2.85f, 0.55f, FiBody0 + 0.008f, FiBody0 + 0.008f);
            Revolve(new Vector3(0, 27.2f, 0), Vector3.UnitY, [(3.6f, 0f), (3.6f, 1.9f), (3.2f, 2.2f), (0f, 2.0f), (0f, 0f)], 16, FiCork0, FiCork1, smooth: 1);
        }
    }

    // ── the Flask of Arrow Shield: a shield on it, an arrow in the shield ───────────────────
    sealed class Shielded : Shape
    {
        static readonly (float H, float R)[] Body =
        [
            (24.6f, 0f), (24.6f, 2.7f), (24.0f, 3.1f), (23.2f, 2.7f), (22.6f, 2.35f), (18.5f, 2.35f), (17.0f, 3.7f), (15.5f, 6.3f),
            (13.0f, 8.5f), (9.5f, 9.5f), (6.0f, 9.2f), (3.0f, 7.7f), (1.0f, 5.3f), (0.2f, 3.2f), (0f, 0f),
        ];

        public Shielded()
        {
            Revolve(Vector3.Zero, Vector3.UnitY, Body, 30, ShGlass0, ShGlass1);
            // a leather belt round it holds the shield
            Ring(new Vector3(0, 9.6f, 0), Vector3.UnitY, Radius(Body, 9.6f) + 0.15f, 0.5f, ShWood0, ShWood1, 4f, 32, 8);
            // the shield, its rim and its boss
            var c = new Vector3(0, 9.6f, 9.4f);
            Ellipsoid(c, Vector3.UnitZ, Vector3.UnitX, 6.4f, 1.0f, 6.4f, ShShield0, ShShield1, 28, 12);
            Ring(c, Vector3.UnitZ, 6.2f, 0.55f, ShGold0, ShGold1, 6f, 32, 8);
            Ball(c + Vector3.UnitZ * 1.0f, 1.25f, ShGold0, ShGold1);
            // an arrow stuck in it, its feathers
            var from = c + new Vector3(1.9f, 2.4f, 0.85f);
            var d = Vector3.Normalize(new Vector3(0.25f, 0.75f, 0.62f));
            var side = Vector3.Normalize(Vector3.Cross(d, Vector3.UnitX));
            Tube([(from - d * 0.8f, 0.4f), (from + d * 3.5f, 0.4f), (from + d * 7f, 0.4f)], side, ShWood0, ShWood1, 1f, caps: true);
            var fl = from + d * 5.6f;
            var w = Vector3.Normalize(Vector3.Cross(side, d));
            Ellipsoid(fl, d, side, 0.12f, 1.5f, 1.0f, ShFeather0, ShFeather1, 12, 8);
            Ellipsoid(fl, d, w, 0.12f, 1.5f, 1.0f, ShFeather0, ShFeather1, 12, 8);
            // the stopper: a cork, a gold collar, an arrowhead
            Revolve(new Vector3(0, 23.4f, 0), Vector3.UnitY, [(2.8f, 0f), (2.8f, 2.25f), (0.3f, 2.05f), (0f, 1.9f), (0f, 0f)], 16, ShWood0, ShWood1, smooth: 1);
            Ring(new Vector3(0, 26.2f, 0), Vector3.UnitY, 2.0f, 0.45f, ShGold0, ShGold1, 4f, 20, 8);
            Facets(new Vector3(0, 26.2f, 0), Vector3.UnitY, [(6.4f, 0f), (2.2f, 3.2f), (1.6f, 1.3f), (0.4f, 1.1f), (0f, 1.2f), (0f, 0f)], 4, ShSteel0, ShSteel1, flat: 0.38f);
        }
    }

    // ── the Flask of Unstable Energy: a crystal in an iron cage, sparks on top ──────────────
    sealed class Crystal : Shape
    {
        static readonly (float H, float R)[] Body = [(21.6f, 0f), (21.6f, 3.2f), (17.2f, 8.4f), (10.6f, 10.2f), (4.0f, 7.2f), (0.6f, 2.6f), (0f, 2.2f), (0f, 0f)];
        static readonly (float H, float R)[] Bands = [(17.2f, 8.4f), (10.6f, 10.2f), (4.0f, 7.2f)];

        public Crystal()
        {
            Facets(Vector3.Zero, Vector3.UnitY, Body, 6, EnCrystal0, EnCrystal1);
            // the cage: three bands round it and a strap down each edge
            foreach (var (h, r) in Bands) Ring(new Vector3(0, h, 0), Vector3.UnitY, r + 0.25f, 0.55f, EnMetal0, EnMetal1, 6f, 32, 8);
            for (int k = 0; k < 6; k++)
            {
                float a = k / 6f * MathF.Tau;
                var er = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)); var et = new Vector3(-MathF.Sin(a), 0, MathF.Cos(a));
                var path = new List<(Vector3, float)>();
                for (float h = 17.2f; h >= 4.0f - 1e-3f; h -= 1.1f) path.Add((er * (Radius(Body, h) + 0.3f) + Vector3.UnitY * h, 0.38f));
                Tube(path, et, EnMetal0, EnMetal1, 1f, caps: false);
            }
            // an iron neck, a knob, and sparks out of it
            Revolve(new Vector3(0, 20.6f, 0), Vector3.UnitY, [(4.6f, 0f), (4.6f, 2.6f), (4.2f, 3.0f), (1.6f, 2.9f), (1.1f, 3.6f), (0.2f, 3.6f), (0f, 3.0f), (0f, 0f)], 20, EnMetal0, EnMetal1, smooth: 1);
            var knob = new Vector3(0, 26.2f, 0);
            Ball(knob, 1.7f, EnMetal0, EnMetal1);
            Revolve(knob, Vector3.UnitY, [(5.6f, 0f), (0f, 0.75f), (0f, 0f)], 10, EnSpark0, EnSpark1, smooth: 1);
            for (int k = 0; k < 4; k++)
            {
                float a = k / 4f * MathF.Tau + 0.4f;
                var axis = Vector3.Normalize(new Vector3(MathF.Cos(a) * MathF.Sin(0.85f), MathF.Cos(0.85f), MathF.Sin(a) * MathF.Sin(0.85f)));
                Revolve(knob + axis * 0.8f, axis, [(3.6f, 0f), (0f, 0.55f), (0f, 0f)], 8, EnSpark0, EnSpark1, smooth: 1);
            }
        }
    }

    // ── the Flaming Oil Potion: a round flask of burning oil, a flame on its cork ───────────
    sealed class Flame : Shape
    {
        static readonly (float H, float R)[] Body =
        [
            (25.6f, 0f), (25.6f, 2.8f), (25.2f, 3.4f), (24.5f, 3.3f), (23.9f, 2.6f), (18.8f, 2.6f), (17.6f, 3.6f), (16.2f, 6.1f),
            (14.0f, 8.4f), (11.0f, 9.8f), (8.0f, 10.1f), (5.0f, 9.4f), (2.4f, 7.4f), (0.7f, 4.6f), (0.05f, 2.0f), (0f, 0f),
        ];

        public Flame()
        {
            Revolve(Vector3.Zero, Vector3.UnitY, Body, 30, OiGlass0, OiGlass1);
            // a rope twice round its neck
            Ring(new Vector3(0, 19.6f, 0), Vector3.UnitY, 3.1f, 0.55f, OiRope0, OiRope1);
            Ring(new Vector3(0, 20.8f, 0), Vector3.UnitY, 3.1f, 0.55f, OiRope0, OiRope1);
            // its cork, and the flame on it: three tongues twisting up, its point curling over
            Revolve(new Vector3(0, 24.2f, 0), Vector3.UnitY, [(2.6f, 0f), (2.6f, 2.0f), (2.2f, 2.4f), (0f, 2.25f), (0f, 0f)], 16, OiCork0, OiCork1, smooth: 1);
            Revolve(new Vector3(0, 26.4f, 0), Vector3.UnitY,
                    [(6.8f, 0f), (5.8f, 0.7f), (4.6f, 1.5f), (3.2f, 2.35f), (1.9f, 2.75f), (0.9f, 2.45f), (0.3f, 1.3f), (0f, 0f)], 24, OiFlame0, OiFlame1,
                    scale: (s, h) => 1 + 0.26f * Smooth(1.2f, 3.0f, h) * MathF.Cos(MathF.Tau * 3 * s + 1.5f * h),
                    bend: h => new Vector3(0.05f * Sq(MathF.Max(0, h - 2.5f)), 0, 0));
        }
    }

    // ── the .TEX ────────────────────────────────────────────────────────────────────────────
    /// <summary>The first picture (mip 0) of a DXT1 entry of a .TEX, or null when it is not one.</summary>
    public static Rgba? Decode(ReadOnlySpan<byte> entry)
    {
        if (entry.Length < 48 || !entry.Slice(4, 8).SequenceEqual("1TXD1TXD"u8)) return null;
        // the sizes are kept the other way round
        int w = BinaryPrimitives.ReadUInt16LittleEndian(entry[18..]), h = BinaryPrimitives.ReadUInt16LittleEndian(entry[16..]);
        int nul = entry[36..].IndexOf((byte)0);
        if (nul < 0 || w < 4 || h < 4) return null;
        int p = 36 + nul + 1;
        if (p + 4 > entry.Length) return null;
        int size = BinaryPrimitives.ReadInt32LittleEndian(entry[p..]);
        if (size != w / 4 * (h / 4) * 8 || p + 4 + size > entry.Length) return null;
        var px = entry.Slice(p + 4, size);
        var img = new Rgba(w, h);
        Span<int> r = stackalloc int[4], g = stackalloc int[4], b = stackalloc int[4];
        int o = 0;
        for (int by = 0; by < h; by += 4)
            for (int bx = 0; bx < w; bx += 4, o += 8)
            {
                int c0 = BinaryPrimitives.ReadUInt16LittleEndian(px[o..]), c1 = BinaryPrimitives.ReadUInt16LittleEndian(px[(o + 2)..]);
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(px[(o + 4)..]);
                (r[0], g[0], b[0]) = C565(c0); (r[1], g[1], b[1]) = C565(c1);
                if (c0 > c1)
                {
                    r[2] = (2 * r[0] + r[1]) / 3; g[2] = (2 * g[0] + g[1]) / 3; b[2] = (2 * b[0] + b[1]) / 3;
                    r[3] = (r[0] + 2 * r[1]) / 3; g[3] = (g[0] + 2 * g[1]) / 3; b[3] = (b[0] + 2 * b[1]) / 3;
                }
                else
                {
                    r[2] = (r[0] + r[1]) / 2; g[2] = (g[0] + g[1]) / 2; b[2] = (b[0] + b[1]) / 2;
                    r[3] = g[3] = b[3] = 0;
                }
                for (int k = 0; k < 16; k++)
                {
                    int s = (int)(bits >> 2 * k & 3), q = ((by + k / 4) * w + bx + k % 4) * 4;
                    img.Pixels[q] = (byte)r[s]; img.Pixels[q + 1] = (byte)g[s]; img.Pixels[q + 2] = (byte)b[s]; img.Pixels[q + 3] = 255;
                }
            }
        return img;
        static (int, int, int) C565(int c) => ((c >> 11 & 31) * 255 / 31, (c >> 5 & 63) * 255 / 63, (c & 31) * 255 / 31);
    }

    /// <summary>
    /// A new DXT1 entry for a .TEX: <paramref name="like"/>'s header with another number, name and size, and every mip down
    /// to 1 x 1 (each half the one before, averaged: the game draws far potions from the small ones).
    /// </summary>
    public static byte[] Entry(ReadOnlySpan<byte> like, uint id, string name, Rgba img)
    {
        if (like.Length < 36 || !like.Slice(4, 8).SequenceEqual("1TXD1TXD"u8)) throw new InvalidDataException("not a DXT1 picture to make one like");
        int w = img.Width, h = img.Height;
        int mips = 1;
        for (int s = Math.Max(w, h); s > 1; s /= 2) mips++;
        var o = new List<byte>(36 + name.Length + 1 + w * h);
        var head = like[..36].ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), id);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(16), (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(18), (ushort)w);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(20), (uint)mips);
        o.AddRange(head);
        o.AddRange(Encoding.Latin1.GetBytes(name));
        o.Add(0);
        var level = img;
        for (int k = 0; k < mips; k++)
        {
            var enc = Tex.EncodeDxt1(level);
            o.AddRange(BitConverter.GetBytes(enc.Length));
            o.AddRange(enc);
            if (k + 1 < mips) level = Half(level);
        }
        var b = o.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(b, b.Length);
        return b;
    }

    static Rgba Half(Rgba s)
    {
        int w = Math.Max(1, s.Width / 2), h = Math.Max(1, s.Height / 2);
        var o = new Rgba(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0;
                    for (int j = 0; j < 2; j++)
                        for (int i = 0; i < 2; i++)
                            sum += s.Pixels[(Math.Min(s.Height - 1, y * 2 + j) * s.Width + Math.Min(s.Width - 1, x * 2 + i)) * 4 + c];
                    o.Pixels[(y * w + x) * 4 + c] = (byte)((sum + 2) / 4);
                }
        return o;
    }
}
