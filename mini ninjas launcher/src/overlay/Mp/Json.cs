using System.Text;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Just enough JSON for the session protocol: flat objects, numbers, strings, and one array of
/// rows.
/// </summary>
/// <remarks>
/// ⚠ NO JSON LIBRARY, for the same reason <see cref="Console.UserSave"/> has none: this is a
/// NativeAOT dll inside the game, where a reflection-based serializer is a trimming hazard, and
/// the need is a handful of known message shapes. Writing them by hand is less code than
/// configuring a serializer and leaves nothing to go wrong at run time that cannot be read here.
/// <para>
/// ⚠ IT IS A READER FOR MESSAGES WE ASKED FOR, not a parser for arbitrary input. It never throws,
/// returns null or a default when a field is missing or malformed, and does not care about
/// anything it was not asked for — which is also what makes it tolerant of the server adding
/// fields, the way the server is tolerant of the game adding them.
/// </para>
/// </remarks>
internal static class Json
{
    /// <summary>The string value of <c>"key": "..."</c>, or null.</summary>
    public static string? Str(string s, string key)
    {
        int i = Find(s, key);
        if (i < 0) return null;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i >= s.Length || s[i] != '"') return null;
        var sb = new StringBuilder();
        for (i++; i < s.Length && s[i] != '"'; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i++;
                // ⚠ \uXXXX TOO: the server's serializer writes < > & ' + and non-ASCII that way,
                // so a rule like `say it's on` would otherwise arrive as `say it's on`.
                if (s[i] == 'u' && i + 4 < s.Length
                    && int.TryParse(s.AsSpan(i + 1, 4), System.Globalization.NumberStyles.HexNumber,
                                    null, out var cp))
                { sb.Append((char)cp); i += 4; continue; }
                sb.Append(s[i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', var c => c });
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    /// <summary>The number value of <c>"key": 12.5</c>, or null.</summary>
    public static double? Num(string s, string key)
    {
        int i = Find(s, key);
        if (i < 0) return null;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        int start = i;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] is '-' or '+' or '.' or 'e' or 'E')) i++;
        return i > start && double.TryParse(s[start..i], System.Globalization.CultureInfo.InvariantCulture,
                                            out var v) ? v : null;
    }

    public static int Int(string s, string key, int fallback = 0) =>
        Num(s, key) is double d ? (int)d : fallback;

    public static bool Bool(string s, string key)
    {
        int i = Find(s, key);
        if (i < 0) return false;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i + 4 <= s.Length && s.Substring(i, 4) == "true";
    }

    /// <summary>Three numbers out of <c>"key": [x, y, z]</c>.</summary>
    public static bool Vec3(string s, string key, out float x, out float y, out float z)
    {
        x = y = z = 0;
        int i = Find(s, key);
        if (i < 0) return false;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i >= s.Length || s[i] != '[') return false;
        int end = s.IndexOf(']', i);
        if (end < 0) return false;
        var parts = s[(i + 1)..end].Split(',');
        if (parts.Length < 3) return false;
        var c = System.Globalization.CultureInfo.InvariantCulture;
        if (!float.TryParse(parts[0].Trim(), c, out x)) return false;
        if (!float.TryParse(parts[1].Trim(), c, out y)) return false;
        if (!float.TryParse(parts[2].Trim(), c, out z)) return false;
        return true;
    }

    /// <summary>
    /// The objects inside <c>"key": [ {...}, {...} ]</c>, each as its own text.
    /// </summary>
    /// <remarks>Brace-counted rather than parsed, so a nested object inside a row survives.</remarks>
    public static List<string> Rows(string s, string key)
    {
        var rows = new List<string>();
        int i = Find(s, key);
        if (i < 0) return rows;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i >= s.Length || s[i] != '[') return rows;
        int depth = 0, start = -1;
        for (i++; i < s.Length; i++)
        {
            if (s[i] == '{') { if (depth++ == 0) start = i; }
            else if (s[i] == '}') { if (--depth == 0 && start >= 0) { rows.Add(s[start..(i + 1)]); start = -1; } }
            else if (s[i] == ']' && depth == 0) break;
        }
        return rows;
    }

    /// <summary>The strings inside <c>"key": ["a","b"]</c>.</summary>
    public static List<string> Strings(string s, string key)
    {
        var outp = new List<string>();
        int i = Find(s, key);
        if (i < 0) return outp;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i >= s.Length || s[i] != '[') return outp;
        int end = s.IndexOf(']', i);
        if (end < 0) return outp;
        foreach (var part in s[(i + 1)..end].Split(','))
        {
            var t = part.Trim().Trim('"');
            if (t.Length > 0) outp.Add(t);
        }
        return outp;
    }

    /// <summary>Where the value after <c>"key":</c> starts, or -1.</summary>
    /// <remarks>
    /// ⚠ MATCHES THE WHOLE KEY, not a substring: looking for "p" must not find "pid", and looking
    /// for "name" must not find a key called "nickname". The quotes and the colon do that.
    /// </remarks>
    static int Find(string s, string key)
    {
        var needle = "\"" + key + "\"";
        int from = 0;
        while (true)
        {
            int i = s.IndexOf(needle, from, StringComparison.Ordinal);
            if (i < 0) return -1;
            int j = i + needle.Length;
            while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
            if (j < s.Length && s[j] == ':') return j + 1;
            from = i + 1;
        }
    }

    // ── writing ─────────────────────────────────────────────────────────────────────────────
    public static string Quote(string? s)
    {
        if (s is null) return "\"\"";
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            if (c is '"' or '\\') sb.Append('\\').Append(c);
            else if (c < ' ') sb.Append(' ');
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    /// <summary>A float as the wire wants it: a dot, never a comma, and not too many digits.</summary>
    public static string F(float v) =>
        v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>As <see cref="Floats"/>, in doubles: a 32-bit id or hash survives exactly.</summary>
    public static double[]? Doubles(string s, string key)
    {
        try
        {
            var at = s.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (at < 0) return null;
            var open = s.IndexOf('[', at);
            if (open < 0) return null;
            var close = s.IndexOf(']', open);
            if (close < 0) return null;
            var parts = s[(open + 1)..close].Split(',', StringSplitOptions.RemoveEmptyEntries);
            var into = new double[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                if (!double.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.Float,
                                     System.Globalization.CultureInfo.InvariantCulture, out into[i]))
                    return null;
            return into;
        }
        catch { return null; }
    }

    /// <summary>Read a flat float array of any length, or null if the key is absent.</summary>
    public static float[]? Floats(string s, string key)
    {
        try
        {
            var at = s.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (at < 0) return null;
            var open = s.IndexOf('[', at);
            if (open < 0) return null;
            var close = s.IndexOf(']', open);
            if (close < 0) return null;
            var parts = s[(open + 1)..close].Split(',', StringSplitOptions.RemoveEmptyEntries);
            var into = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                if (!float.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out into[i]))
                    return null;
            return into;
        }
        catch { return null; }
    }

    /// <summary>Read a nine-element float array, as the orientation matrix is sent.</summary>
    public static bool Mat9(string s, string key, float[] into)
    {
        try
        {
            var at = s.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (at < 0) return false;
            var open = s.IndexOf('[', at);
            if (open < 0) return false;
            var close = s.IndexOf(']', open);
            if (close < 0) return false;
            var parts = s[(open + 1)..close].Split(',');
            if (parts.Length < 9) return false;
            for (int i = 0; i < 9; i++)
                if (!float.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out into[i]))
                    return false;
            return true;
        }
        catch { return false; }
    }
}
