namespace MiniNinjas.Launcher.Skins;

// ⚠ PLAIN ON PURPOSE: nothing in this file needs the rest of the launcher, so the in-game console can be built
// with it as well. The author wants to make and change presets while playing next; this is the part both will share.

/// <summary>
/// Something of a ninja's in colours somebody picked, with a name (<paramref name="Colour"/>: see <see cref="Presets.Read"/>).
/// </summary>
/// <remarks>
/// ⚠ Known by its <paramref name="Id"/> and nothing else: the name and the colour change as they like, and what
/// is worn stays worn. It is kept in skins.db, which several programs may have open at once and which each of
/// them looks at again.
/// </remarks>
public sealed record PresetRow(string Id, string Part, string Name, string Colour, DateTime Added);

/// <summary>One of the colours something has.</summary>
/// <param name="Name">What of it has that colour: "Suit".</param>
/// <param name="Own">The colour it has in the game.</param>
/// <param name="Hides">It can be left off altogether.</param>
public sealed record PresetColour(string Name, string Own, bool Hides = false);

/// <summary>Something that can be had in any colour.</summary>
/// <param name="Custom">What the one to try colours on is called.</param>
/// <param name="What">What of it changes colour: "the stripes".</param>
/// <param name="Slot">The game's picture of it (ModCompiler.SlotTex's name).</param>
/// <param name="Paint">Puts colours in that picture: four bytes a point, its width, the colours as <see cref="Presets.Read"/> gives them. It is changed in place.</param>
public sealed record PresetKind(string Part, string Custom, string What, string Slot, PresetColour[] Colours, Action<byte[], int, string[]> Paint);

public static class Presets
{
    /// <summary>What can have presets.</summary>
    public static readonly PresetKind[] Kinds =
    [
        new("hiro.body", "Custom Suit", "the suit", "Hiro", [new("Suit", "#373938")], (p, w, c) => PaintSuit(p, w, c[0], HiroSuit)),
        new("hiro.pack", "Custom Backpack", "the red part", "Pack", [new("Red part", "#8C0008")], (p, w, c) => PaintRed(p, w, c[0], 140, 1.6f, 2.2f)),
        new("futo.body", "Custom Suit", "the suit", "Futo", [new("Suit", "#4B4C4D")], (p, w, c) => PaintSuit(p, w, c[0], FutoSuit)),
        new("suzume.body", "Custom Suit", "the suit", "Suzume", [new("Suit", "#3C3C3C")], (p, w, c) => PaintSuit(p, w, c[0], SuzumeSuit)),
        new("suzume.weapon", "Custom Flute", "the stripes", "Blowpipe", [new("Stripe", "#8B0000")], (p, w, c) => PaintStripes(p, c[0])),
        new("kunoichi.body", "Custom Suit", "the suit, the stars and the red parts", "Kunoichi",
            [new("Suit", "#656C81"), new("Stars", "#7985A4", Hides: true), new("Red parts", "#833846")], PaintKunoichi),
    ];

    public static PresetKind? Of(string part) => Kinds.FirstOrDefault(k => k.Part == part);
    public static bool Can(string part) => Of(part) is not null;

    /// <summary>
    /// There is always one that is not a preset yet, to try colours on: it is called this and then what it is for.
    /// It has no name of its own and cannot be deleted.
    /// </summary>
    public const string Custom = "custom:";

    /// <summary>The colours new ones start out in, one after the other.</summary>
    public static readonly string[] Start = ["#1F4FD8", "#1E9E4A", "#8A2BE2", "#E0A800", "#E8622A", "#E23D96", "#17B5B5", "#D8D8D8"];

    // ── the colours of one, as they are kept ────────────────────────────────────────────────

    /// <summary>
    /// The colours in <see cref="PresetRow.Colour"/>, one for each the thing has: "#RRGGBB", or "" for the one it has in
    /// the game; with a "-" before it, it is left off (and the colour is the one it comes back in). Kept with commas
    /// between them; what is missing at the end is as in the game.
    /// </summary>
    public static string[] Read(PresetKind kind, string colours)
    {
        var all = colours.Split(',');
        return [.. kind.Colours.Select((_, i) => i < all.Length ? all[i] : "")];
    }

    public static string Write(string[] colours) => string.Join(',', colours).TrimEnd(',');

    public static bool Hidden(string colour) => colour.StartsWith('-');

    /// <summary>The colour itself, whether it is left off or not ("" for the game's).</summary>
    public static string Bare(string colour) => colour.TrimStart('-');

    // ── painting ────────────────────────────────────────────────────────────────────────────

    /// <summary>A piece of a picture, from 0 to 1 across and down.</summary>
    readonly record struct Box(float Left, float Top, float Right, float Bottom)
    {
        public bool Has(float x, float y) => x >= Left && x < Right && y >= Top && y < Bottom;
        public static Box Px(int left, int top, int right, int bottom) => new(left / 2048f, top / 1024f, right / 2048f, bottom / 1024f);
    }

    /// <summary>How to tell a gray suit from everything else in the picture.</summary>
    /// <param name="Plain">How light most of it is: there it is the picked colour itself, darker in its folds and lighter in its shine.</param>
    /// <param name="Dark">Darker than this is something black, not the suit.</param>
    /// <param name="Light">And lighter than this something white.</param>
    /// <param name="Tint">How much colour it has of its own at most.</param>
    /// <param name="In">Where in the picture it is (everywhere).</param>
    /// <param name="Not">Where something else is just as gray.</param>
    sealed record Suit(float Plain, (float From, float To) Dark, (float From, float To) Light, (float From, float To) Tint, Box[]? In = null, Box[]? Not = null);

    // Hiro's is the only thing in his picture with no colour in it at all (his skin, his sandals and the strap round his
    // leg are brown, his nets and bands black) but for the white of his eye.
    static readonly Suit HiroSuit = new(57, (16, 28), (112, 130), (0.13f, 0.20f), Not: [new(0.749f, 0, 0.878f, 0.258f)]);
    static readonly Suit FutoSuit = new(76, (30, 44), (112, 130), (0.13f, 0.20f), Not: [Box.Px(600, 540, 952, 662)]);     // (not the nets on his arms)
    // ⚠ her hair is gray too, only darker (33; the darkest of her suit is 50), with a shine in it, and so is what ties it up
    static readonly Suit SuzumeSuit = new(64, (37, 47), (112, 125), (0.13f, 0.20f), Not: [Box.Px(980, 230, 1115, 350), Box.Px(680, 284, 785, 452)]);
    // hers is bluish, and what she has round her shins and feet plain gray
    static readonly Suit KunoichiSuit = new(109, (16, 28), (150, 175), (0.28f, 0.38f), In: [Box.Px(512, 282, 1545, 722), Box.Px(1112, 0, 1538, 285), Box.Px(1528, 592, 2048, 1024)]);

    static int Rgb(string colour) => Convert.ToInt32(colour.TrimStart('#'), 16);
    static float Ramp(float x, float from, float to) => Math.Clamp((x - from) / (to - from), 0, 1);
    static float Light(byte[] p, int i) => p[i] * 0.299f + p[i + 1] * 0.587f + p[i + 2] * 0.114f;
    static byte Mix(byte was, float to, float much) => (byte)Math.Clamp(was + (to - was) * much + 0.5f, 0, 255);

    static void PaintSuit(byte[] rgba, int width, string colour, Suit s)
    {
        if (colour.Length == 0) return;
        int rgb = Rgb(colour), height = rgba.Length / 4 / width;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                float fx = (x + 0.5f) / width, fy = (y + 0.5f) / height;
                if (s.In is { } inside && !inside.Any(b => b.Has(fx, fy)) || s.Not is { } outside && outside.Any(b => b.Has(fx, fy))) continue;
                int i = (y * width + x) * 4;
                int most = Math.Max(rgba[i], Math.Max(rgba[i + 1], rgba[i + 2])), least = Math.Min(rgba[i], Math.Min(rgba[i + 1], rgba[i + 2]));
                float light = Light(rgba, i);
                // how much of it is suit (in between along the edges, so they stay smooth)
                float suit = (1 - Ramp((most - least) / (float)Math.Max(1, most), s.Tint.From, s.Tint.To)) * Ramp(light, s.Dark.From, s.Dark.To) * (1 - Ramp(light, s.Light.From, s.Light.To));
                // ⚠ a suit with some blue in it is not to be mistaken for skin
                if (s.Tint.From > 0.2f) suit *= 1 - Ramp(rgba[i] - rgba[i + 2], 4, 14);
                if (suit <= 0) continue;
                float k = light / s.Plain;
                for (int c = 0; c < 3; c++)
                {
                    float to = rgb >> (16 - c * 8) & 255;
                    rgba[i + c] = Mix(rgba[i + c], k <= 1 ? to * k : to + (255 - to) * Math.Min(1, (k - 1) * 0.35f), suit);
                }
            }
    }

    /// <summary>What is red, in another colour. <paramref name="plain"/>: how red most of it is; it is red when there is <paramref name="from"/> to <paramref name="to"/> times as much red in it as anything else.</summary>
    static void PaintRed(byte[] rgba, int width, string colour, float plain, float from, float to, Box[]? within = null)
    {
        if (colour.Length == 0) return;
        int rgb = Rgb(colour), height = rgba.Length / 4 / width;
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            int r = rgba[i];
            float red = Ramp(r / (float)Math.Max(1, (int)Math.Max(rgba[i + 1], rgba[i + 2])), from, to) * Ramp(r, 22, 34);
            if (red <= 0 || within is { } inside && !inside.Any(b => b.Has((i / 4 % width + 0.5f) / width, (i / 4 / width + 0.5f) / height))) continue;
            float k = Math.Min(1.15f, r / plain);
            for (int c = 0; c < 3; c++) rgba[i + c] = Mix(rgba[i + c], (rgb >> (16 - c * 8) & 255) * k, red);
        }
    }

    /// <summary>The flute's red stripes in another colour.</summary>
    static void PaintStripes(byte[] rgba, string colour)
    {
        if (colour.Length == 0) return;
        int rgb = Rgb(colour);
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            int r = rgba[i];
            if (r <= 50 || r <= 2.2f * Math.Max(rgba[i + 1], rgba[i + 2])) continue;
            // as light or dark here as the red is (most of it is darker than 139)
            float k = Math.Min(1.15f, r / 139f);
            for (int c = 0; c < 3; c++) rgba[i + c] = (byte)Math.Min(255, (rgb >> (16 - c * 8) & 255) * k + 0.5f);
        }
    }

    // ── Kunoichi: her suit, the stars on it, and what is red ────────────────────────────────

    static readonly Box[] KunoichiRed = [Box.Px(0, 185, 530, 1024), Box.Px(512, 452, 1046, 508), Box.Px(1526, 245, 1630, 642)];

    /// <summary>Where the sixteen stars are in her picture (of 2048 across and 1024 down).</summary>
    static readonly (int X, int Y)[] Stars =
    [
        (1224, 42), (1338, 55), (1304, 159), (1189, 213), (1201, 343), (1367, 317), (1142, 455), (1250, 470), (1361, 447),
        (617, 609), (869, 580), (759, 660), (1124, 582), (992, 660), (1281, 660), (1433, 578),
    ];

    static void PaintKunoichi(byte[] rgba, int width, string[] colours)
    {
        string suit = colours[0], stars = colours[1], red = colours[2];
        if (suit.Length > 0 || stars.Length > 0)
        {
            // the stars come off, the suit is painted, and they go back on
            var star = TakeOffStars(rgba, width, out var shade);
            PaintSuit(rgba, width, suit, KunoichiSuit);
            if (!Hidden(stars))
            {
                int rgb = Rgb(stars.Length > 0 ? stars : Of("kunoichi.body")!.Colours[1].Own);
                for (int i = 0; i < star.Length; i++)
                    for (int c = 0; star[i] > 0 && c < 3; c++) rgba[i * 4 + c] = Mix(rgba[i * 4 + c], (rgb >> (16 - c * 8) & 255) * shade[i], star[i]);
            }
        }
        PaintRed(rgba, width, red, 132, 1.35f, 1.55f, KunoichiRed);
    }

    /// <summary>Her suit as if there had never been stars on it.</summary>
    /// <param name="shade">How light the cloth is under each point of a star.</param>
    /// <returns>How much of a star every point was.</returns>
    static float[] TakeOffStars(byte[] rgba, int width, out float[] shade)
    {
        int height = rgba.Length / 4 / width;
        var star = new float[width * height];
        shade = new float[width * height];
        // ⚠ what is left to tell them by is how blue they are: 42 more blue than red in every one of them, also in those
        // that lie in the shade; the cloth has 28 at most
        int Blue(int at) => rgba[at * 4 + 2] - rgba[at * 4];
        int reach = Math.Max(1, (int)MathF.Round(width / 512f));
        foreach (var (cx, cy) in Stars)
        {
            int x0 = Math.Max(1, (cx - 54) * width / 2048), x1 = Math.Min(width - 1, (cx + 54) * width / 2048);
            int y0 = Math.Max(1, (cy - 44) * height / 1024), y1 = Math.Min(height - 1, (cy + 44) * height / 1024);
            var on = new HashSet<int>();
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    if (Blue(y * width + x) >= 34)
                        // its edges too
                        for (int dy = -reach; dy <= reach; dy++)
                            for (int dx = -reach; dx <= reach; dx++)
                                if (x + dx >= x0 && x + dx < x1 && y + dy >= y0 && y + dy < y1) on.Add((y + dy) * width + x + dx);
            if (on.Count == 0) continue;

            // the cloth goes on underneath as it is around them: every point becomes what its neighbours are, until it settles
            var cloth = on.ToDictionary(at => at, _ => new float[3]);
            var points = on.Order().ToArray();
            for (int c = 0; c < 3; c++)
            {
                float Near(int at) => cloth.TryGetValue(at, out var v) ? v[c] : rgba[at * 4 + c];
                float sum = 0; int n = 0;
                foreach (var at in points) foreach (int by in new[] { at - 1, at + 1, at - width, at + width }) if (!on.Contains(by)) { sum += rgba[by * 4 + c]; n++; }
                foreach (var at in points) cloth[at][c] = sum / Math.Max(1, n);
                for (int turn = 0; turn < 60; turn++)
                    foreach (var at in points) cloth[at][c] = (Near(at - 1) + Near(at + 1) + Near(at - width) + Near(at + width)) / 4;
            }
            foreach (var (at, v) in cloth)
            {
                float bare = v[2] - v[0];
                star[at] = Math.Clamp((Blue(at) - bare - 2) / Math.Max(8, 38 - bare), 0, 1);
                shade[at] = 0.3f + 0.7f * Math.Min(1.1f, (v[0] * 0.299f + v[1] * 0.587f + v[2] * 0.114f) / 109);
                for (int c = 0; c < 3; c++) rgba[at * 4 + c] = (byte)Math.Clamp(v[c] + 0.5f, 0, 255);
            }
        }
        return star;
    }
}
