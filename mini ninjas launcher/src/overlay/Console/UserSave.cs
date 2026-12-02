namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The launcher's <c>globalUserSaveFile</c>, read and written from inside the game.
/// </summary>
/// <remarks>
/// This is the SAME file the Python launcher has always used, so a user updating from it keeps
/// their saved fov, pov, camera and binds instead of finding them silently ignored.
/// <para>
/// ⚠ UNKNOWN KEYS ARE PRESERVED VERBATIM. The file is shared: it also holds <c>platform_pos</c>,
/// <c>spawn_point</c>, <c>input_scan_ms</c> and whatever a later version adds. Rewriting it from a
/// typed model would quietly drop every key this build does not know about, so each value is kept
/// as its raw JSON text and only the keys being changed are replaced.
/// </para>
/// <para>
/// ⚠ WRITES ARE DEBOUNCED. A held bind (<c>bind pageup hold pov +5</c>) runs its command every
/// frame, and saving on each one would hammer the disk sixty times a second. Changes mark the file
/// dirty and <see cref="Flush"/> writes at most twice a second from the frame tick.
/// </para>
/// <para>
/// ⚠ NO JSON LIBRARY. This runs in a NativeAOT DLL where a reflection-based serializer is a
/// trimming hazard, and the need here is a flat object with raw passthrough - which is less code
/// than configuring one.
/// </para>
/// </remarks>
internal static class UserSave
{
    const string FileName = "globalUserSaveFile";

    static readonly List<KeyValuePair<string, string>> _raw = [];
    static string? _path;
    static bool _dirty, _loaded;
    static long _lastWrite;

    /// <summary>
    /// Where the file is.
    /// </summary>
    /// <remarks>
    /// The overlay lives inside ninja.exe, whose folder is <c>ModdedGame</c> - a subfolder of the
    /// launcher's own. So the file is one level up; a couple of further parents are tried in case
    /// the game folder is nested differently, and failing that the nearest sensible spot is used so
    /// a first write still lands somewhere the launcher will look.
    /// </remarks>
    static string? Resolve()
    {
        try
        {
            var d = AppContext.BaseDirectory;
            for (int i = 0; i < 4 && !string.IsNullOrEmpty(d); i++)
            {
                var c = Path.Combine(d, FileName);
                if (File.Exists(c)) return c;
                d = Path.GetDirectoryName(d.TrimEnd(Path.DirectorySeparatorChar));
            }
            var up = Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            return up is null ? null : Path.Combine(up, FileName);
        }
        catch { return null; }
    }

    /// <summary>
    /// Point this at a specific file and read it. The seam the round-trip test uses.
    /// </summary>
    /// <remarks>
    /// ⚠ THE TEST MUST NOT TOUCH THE REAL FILE. It holds the user's settings and is shared with
    /// the Python launcher, so the test drives a temporary copy through exactly this code rather
    /// than a reimplementation of it.
    /// </remarks>
    internal static bool LoadFrom(string path)
    {
        _loaded = true;
        _path = path;
        _dirty = false;
        _lastWrite = 0;
        try
        {
            _raw.Clear();
            if (!File.Exists(path)) return false;
            Parse(File.ReadAllText(path));
            return _raw.Count > 0;
        }
        catch { return false; }
    }

    public static void Load()
    {
        if (_loaded) return;
        _loaded = true;
        _path = Resolve();
        Win32.Log("usersave: " + (_path ?? "not found"));
        try
        {
            if (_path is null || !File.Exists(_path)) return;
            Parse(File.ReadAllText(_path));
            Win32.Log($"usersave: {_raw.Count} key(s) read");
        }
        catch (Exception e) { Win32.Log("usersave: read failed " + e.Message); }
    }

    // ── a flat JSON object, values kept as text ──────────────────────────────────────────────
    static void Parse(string s)
    {
        _raw.Clear();
        int i = s.IndexOf('{');
        if (i < 0) return;
        i++;
        while (i < s.Length)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',')) i++;
            if (i >= s.Length || s[i] == '}') return;
            if (s[i] != '"') return;
            int ks = ++i;
            while (i < s.Length && s[i] != '"') { if (s[i] == '\\') i++; i++; }
            if (i >= s.Length) return;
            var key = s[ks..i];
            i++;
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ':')) i++;
            int vs = i;
            i = SkipValue(s, i);
            if (i <= vs) return;
            _raw.Add(new(key, s[vs..i].Trim()));
        }
    }

    /// <summary>Walk one JSON value, balancing braces and brackets and respecting strings.</summary>
    static int SkipValue(string s, int i)
    {
        if (i >= s.Length) return i;
        if (s[i] == '"')
        {
            i++;
            while (i < s.Length && s[i] != '"') { if (s[i] == '\\') i++; i++; }
            return Math.Min(i + 1, s.Length);
        }
        if (s[i] is '{' or '[')
        {
            int depth = 0;
            bool str = false;
            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (str) { if (c == '\\') i++; else if (c == '"') str = false; continue; }
                if (c == '"') { str = true; continue; }
                if (c is '{' or '[') depth++;
                else if (c is '}' or ']') { depth--; if (depth == 0) return i + 1; }
            }
            return i;
        }
        while (i < s.Length && s[i] != ',' && s[i] != '}' && !char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    // ── reading ──────────────────────────────────────────────────────────────────────────────
    public static string? Raw(string key)
    {
        foreach (var kv in _raw) if (kv.Key == key) return kv.Value;
        return null;
    }

    public static float? Num(string key)
    {
        var r = Raw(key);
        if (r is null || r == "null") return null;
        return float.TryParse(r, System.Globalization.NumberStyles.Float,
                              System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    public static bool? Bool(string key) => Raw(key) switch
    {
        "true" => true,
        "false" => false,
        _ => null,
    };

    /// <summary>Members of a flat object value, as raw text, for <c>camera</c> and <c>binds</c>.</summary>
    public static List<KeyValuePair<string, string>> Object(string key)
    {
        var outv = new List<KeyValuePair<string, string>>();
        var r = Raw(key);
        if (r is null || r.Length < 2 || r[0] != '{') return outv;
        int i = 1;
        while (i < r.Length)
        {
            while (i < r.Length && (char.IsWhiteSpace(r[i]) || r[i] == ',')) i++;
            if (i >= r.Length || r[i] == '}') break;
            if (r[i] != '"') break;
            int ks = ++i;
            while (i < r.Length && r[i] != '"') { if (r[i] == '\\') i++; i++; }
            var k = r[ks..i];
            i++;
            while (i < r.Length && (char.IsWhiteSpace(r[i]) || r[i] == ':')) i++;
            int vs = i;
            i = SkipValue(r, i);
            outv.Add(new(k, r[vs..i].Trim()));
        }
        return outv;
    }

    /// <summary>Members of a raw object VALUE (not a top-level key), for nested maps.</summary>
    /// <remarks>
    /// <c>entity_presets</c> is an object of objects, so reading it needs one more level than
    /// <see cref="Object"/> gives: that takes a key, this takes the text a key mapped to.
    /// </remarks>
    public static List<KeyValuePair<string, string>> ObjectIn(string raw)
    {
        var outv = new List<KeyValuePair<string, string>>();
        if (raw.Length < 2 || raw[0] != '{') return outv;
        int i = 1;
        while (i < raw.Length)
        {
            while (i < raw.Length && (char.IsWhiteSpace(raw[i]) || raw[i] == ',')) i++;
            if (i >= raw.Length || raw[i] == '}') break;
            if (raw[i] != '"') break;
            int ks = ++i;
            while (i < raw.Length && raw[i] != '"') { if (raw[i] == '\\') i++; i++; }
            var k = raw[ks..i];
            i++;
            while (i < raw.Length && (char.IsWhiteSpace(raw[i]) || raw[i] == ':')) i++;
            int vs = i;
            i = SkipValue(raw, i);
            outv.Add(new(k, raw[vs..i].Trim()));
        }
        return outv;
    }

    public static string Unquote(string v) =>
        v.Length >= 2 && v[0] == '"' ? v[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\") : v;

    public static string Quote(string v) =>
        "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string Fixed(float v) =>
        v.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    // ── writing ──────────────────────────────────────────────────────────────────────────────
    public static void Set(string key, string? rawJson)
    {
        for (int i = 0; i < _raw.Count; i++)
        {
            if (_raw[i].Key != key) continue;
            if (rawJson is null) _raw.RemoveAt(i);
            else _raw[i] = new(key, rawJson);
            _dirty = true;
            return;
        }
        if (rawJson is not null) { _raw.Add(new(key, rawJson)); _dirty = true; }
    }

    /// <summary>Write if anything changed and enough time has passed. Called from the frame tick.</summary>
    public static void Flush(bool force = false)
    {
        if (!_dirty || _path is null) return;
        long now = Environment.TickCount64;
        if (!force && now - _lastWrite < 500) return;
        _lastWrite = now;
        _dirty = false;
        try
        {
            var sb = new System.Text.StringBuilder("{\n");
            for (int i = 0; i < _raw.Count; i++)
                sb.Append("  ").Append(Quote(_raw[i].Key)).Append(": ").Append(_raw[i].Value)
                  .Append(i == _raw.Count - 1 ? "\n" : ",\n");
            sb.Append("}\n");
            // ⚠ VIA A TEMPORARY FILE. The game can be killed at any moment, and a half-written
            // save file would lose every key in it, not just ours.
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, sb.ToString());
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception e) { Win32.Log("usersave: write failed " + e.Message); }
    }
}
