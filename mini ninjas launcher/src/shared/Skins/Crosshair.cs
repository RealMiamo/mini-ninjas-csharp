using System.Globalization;

namespace MiniNinjas.Launcher.Skins;

// ⚠ PLAIN ON PURPOSE: the in-game console is built with this file too, and it is the console that draws the
// crosshair into the game. What the launcher shows and what the game shows is the same picture because of it.

/// <summary>
/// A crosshair somebody made: lines, a dot and a circle, round the middle of a picture as big as the game's own.
/// </summary>
/// <remarks>
/// Kept as text ("lines=10,3,5;dot=3;..."), in skins.db and in the file the console reads. Sizes are in points of
/// that picture. ⚠ The game's own reaches <see cref="Reach"/> from the middle and nothing here goes further: how
/// much of the picture round it the game draws is not known.
/// </remarks>
public sealed record Crosshair
{
    /// <summary>How wide and how tall the game's picture is.</summary>
    public const int Side = 128;
    public const float Reach = 44;

    /// <summary>The game's own crosshair (or whatever a texture pack made of it).</summary>
    public const string Game = "game";

    /// <summary>Whose there are: one for everybody, and one for each ninja (<see cref="NinjaDef.Key"/>).</summary>
    public const string Global = "global";

    public bool Lines { get; init; } = true;
    /// <summary>The line above the middle (without it, it is a T).</summary>
    public bool Top { get; init; } = true;
    public float Length { get; init; } = 10;
    public float Thick { get; init; } = 3;
    /// <summary>From the middle to where the lines begin.</summary>
    public float Gap { get; init; } = 6;
    /// <summary>How far the lines are turned, in degrees (45: an X).</summary>
    public float Turn { get; init; }
    /// <summary>How wide the dot is; 0: no dot.</summary>
    public float Dot { get; init; }
    /// <summary>How far out the circle is; 0: no circle.</summary>
    public float Ring { get; init; }
    public float RingThick { get; init; } = 2;
    /// <summary>How thick the line round everything is; 0: none.</summary>
    public float Edge { get; init; }
    /// <summary>How see-through it is not, in percent.</summary>
    public float Solid { get; init; } = 100;
    public string LineColour { get; init; } = "#00FF3C";
    public string DotColour { get; init; } = "#00FF3C";
    public string RingColour { get; init; } = "#00FF3C";
    public string EdgeColour { get; init; } = "#000000";

    /// <summary>What to begin with.</summary>
    public static readonly (string Name, Crosshair Look)[] Styles =
    [
        ("Cross", new() { Edge = 1 }),
        ("Cross + dot", new() { Dot = 4, Edge = 1 }),
        ("T", new() { Top = false, Edge = 1 }),
        ("X", new() { Turn = 45, Length = 12, Gap = 5, Edge = 1 }),
        ("Dot", new() { Lines = false, Dot = 8, Edge = 1 }),
        ("Circle", new() { Lines = false, Ring = 16, RingThick = 2, Edge = 1 }),
        ("Circle + dot", new() { Lines = false, Ring = 16, RingThick = 2, Dot = 4, Edge = 1 }),
        ("Scope", new() { Ring = 22, RingThick = 2, Length = 12, Gap = 16, Thick = 2, Dot = 3, Edge = 1 }),
    ];

    // ── as text ─────────────────────────────────────────────────────────────────────────────

    static string N(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    public override string ToString() =>
        $"lines={(Lines ? 1 : 0)},{(Top ? 1 : 0)},{N(Length)},{N(Thick)},{N(Gap)},{N(Turn)};dot={N(Dot)};ring={N(Ring)},{N(RingThick)};edge={N(Edge)};solid={N(Solid)};colours={LineColour},{DotColour},{RingColour},{EdgeColour}";

    /// <summary>The crosshair in a text. Null for the game's own, and for what is no crosshair.</summary>
    public static Crosshair? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains('=')) return null;
        var has = new Dictionary<string, string[]>();
        foreach (var bit in text.Split(';'))
            if (bit.Split('=') is [var key, var value]) has[key.Trim()] = [.. value.Split(',').Select(v => v.Trim())];
        var it = new Crosshair();
        float F(string key, int i, float or, float least, float most) =>
            has.TryGetValue(key, out var v) && i < v.Length && float.TryParse(v[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && float.IsFinite(f) ? Math.Clamp(f, least, most) : or;
        string C(int i, string or) =>
            has.TryGetValue("colours", out var v) && i < v.Length && v[i].Length == 7 && v[i][0] == '#' && v[i][1..].All(Uri.IsHexDigit) ? v[i].ToUpperInvariant() : or;
        return it with
        {
            Lines = F("lines", 0, 1, 0, 1) > 0, Top = F("lines", 1, 1, 0, 1) > 0,
            Length = F("lines", 2, it.Length, 1, Reach), Thick = F("lines", 3, it.Thick, 1, 20), Gap = F("lines", 4, it.Gap, 0, Reach), Turn = F("lines", 5, 0, 0, 90),
            Dot = F("dot", 0, 0, 0, Reach), Ring = F("ring", 0, 0, 0, Reach), RingThick = F("ring", 1, it.RingThick, 1, 20),
            Edge = F("edge", 0, 0, 0, 6), Solid = F("solid", 0, 100, 5, 100),
            LineColour = C(0, it.LineColour), DotColour = C(1, it.DotColour), RingColour = C(2, it.RingColour), EdgeColour = C(3, it.EdgeColour),
        };
    }

    // ── as a picture ────────────────────────────────────────────────────────────────────────

    static float Box(float x, float y, float cx, float cy, float hx, float hy)
    {
        float qx = Math.Abs(x - cx) - hx, qy = Math.Abs(y - cy) - hy;
        return MathF.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0);
    }

    /// <summary>It as a picture <see cref="Side"/> wide: four bytes a point, red first.</summary>
    /// <param name="scale">How many times bigger than that (sharper, for looking at).</param>
    public byte[] Draw(int scale = 1)
    {
        int side = Side * scale;
        var to = new byte[side * side * 4];
        float turn = Turn * MathF.PI / 180, cos = MathF.Cos(turn), sin = MathF.Sin(turn);
        // nothing sticks out further than the game's own does
        float far = Reach - Edge, from = Math.Min(Gap, far - 1), until = Math.Min(from + Length, far);
        float half = (until - from) / 2, mid = (from + until) / 2, thin = Thick / 2, round = Math.Min(Ring, far - RingThick / 2);
        (byte R, byte G, byte B) Rgb(string c) { int v = Convert.ToInt32(c[1..], 16); return ((byte)(v >> 16), (byte)(v >> 8), (byte)v); }
        var (lines, dot, ring, edge) = (Rgb(LineColour), Rgb(DotColour), Rgb(RingColour), Rgb(EdgeColour));
        // ⚠ a point with nothing on it still has a colour: the game blends it with its neighbours
        var none = Edge > 0 ? edge : Lines ? lines : Dot > 0 ? dot : ring;
        const float off = 1e6f;
        for (int py = 0; py < side; py++)
            for (int px = 0; px < side; px++)
            {
                float x = (px + 0.5f) / scale - Side / 2f, y = (py + 0.5f) / scale - Side / 2f;
                float dLine = off, dDot = off, dRing = off;
                if (Lines)
                {
                    // turned the other way round instead of turning the lines
                    float u = x * cos + y * sin, v = y * cos - x * sin;
                    dLine = Math.Min(Math.Min(Box(u, v, mid, 0, half, thin), Box(u, v, -mid, 0, half, thin)), Box(u, v, 0, mid, thin, half));
                    if (Top) dLine = Math.Min(dLine, Box(u, v, 0, -mid, thin, half));
                }
                float d = MathF.Sqrt(x * x + y * y);
                if (Dot > 0) dDot = d - Math.Min(Dot / 2, far);
                if (Ring > 0) dRing = Math.Abs(d - round) - RingThick / 2;
                float Cover(float away) => Math.Clamp(0.5f - away * scale, 0, 1);
                float all = Cover(Math.Min(dLine, Math.Min(dDot, dRing)) - Edge);
                float r = none.R, g = none.G, b = none.B;
                if (all > 0)
                {
                    (r, g, b) = (edge.R, edge.G, edge.B);
                    void Over((byte R, byte G, byte B) c, float away)
                    {
                        float k = Cover(away) / all;
                        if (k > 0) (r, g, b) = (r + (c.R - r) * k, g + (c.G - g) * k, b + (c.B - b) * k);
                    }
                    Over(ring, dRing); Over(lines, dLine); Over(dot, dDot);
                }
                int i = (py * side + px) * 4;
                to[i] = (byte)(r + 0.5f); to[i + 1] = (byte)(g + 0.5f); to[i + 2] = (byte)(b + 0.5f);
                to[i + 3] = (byte)(all * Solid / 100 * 255 + 0.5f);
            }
        return to;
    }
}
