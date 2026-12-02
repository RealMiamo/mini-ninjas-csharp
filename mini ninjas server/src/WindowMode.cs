namespace MiniNinjas.Mp;

/// <summary>
/// Puts the game in a window, or back in fullscreen, through its own config file.
/// </summary>
/// <remarks>
/// ⚠ FORCING THE DEVICE IS NOT ENOUGH, AND NOT ENOUGH IS WORSE THAN NOTHING. The overlay can turn
/// a fullscreen device request into a windowed one behind the engine's back, and that is what lets
/// two copies exist at all — but the engine goes on believing it is running at the resolution it
/// chose. It lays its Bink movies, its menus and its HUD out for that resolution, so they are
/// drawn for 1920x1080 into a smaller frame and arrive zoomed in.
/// <para>
/// ⚠ AND THE SIZE IS NOT OURS TO INVENT. Measured with two copies: 1280x720 kept both alive,
/// 960x540 killed one during device setup, and 940x530 killed both before the draw thread ever
/// started. The engine validates the mode, so the only sizes worth asking for are the ordinary
/// ones. Two 1280x720 windows do not fit side by side on a 1920x1080 screen; the overlay cascades
/// them instead.
/// </para>
/// <para>
/// ⚠ AND IT MUST BE PUT BACK. A leftover <c>Resolution 1280 720</c> makes the next FULLSCREEN
/// launch render at 720p on a 1080p screen — which looks, again, zoomed in. <see cref="Restore"/>
/// is what the copies' own exit triggers.
/// </para>
/// </remarks>
static class WindowMode
{
    const int WindowW = 1280, WindowH = 720;

    /// <summary>What each main.ini said before we touched it, so both can be put back exactly.</summary>
    static readonly Dictionary<string, string> _original = [];

    /// <summary>
    /// The game's own copy of main.ini, beside its saves.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS IS THE ONE THAT DECIDES. The game writes its display settings here, and what is
    /// here wins over the file in the game folder — a `Window` line left in this copy made every
    /// later launch windowed while the game folder looked perfectly clean. It is also where the
    /// game puts `Window` itself after running windowed once, which is how it got there.
    /// </remarks>
    static IEnumerable<string> UserInis()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        foreach (var root in new[]
                 {
                     Path.Combine(home, "Saved Games", "Eidos", "Mini Ninjas"),
                     Path.Combine(docs, "Eidos", "Mini Ninjas"),
                 })
        {
            var p = Path.Combine(root, "main.ini");
            if (File.Exists(p)) yield return p;
        }
    }

    /// <summary>Ask the engine for a window of a size it is known to accept.</summary>
    public static void Windowed(string gameDir, Action<string> log)
    {
        var files = new List<string>();
        var inGame = Path.Combine(gameDir ?? "", "main.ini");
        if (File.Exists(inGame)) files.Add(inGame);
        files.AddRange(UserInis());

        if (files.Count == 0)
        {
            log("main.ini: not found — the copies keep the mode the game already has");
            return;
        }

        foreach (var path in files)
        {
            try
            {
                var text = File.ReadAllText(path);
                if (!_original.ContainsKey(path)) _original[path] = text;

                var kept = new List<string>();
                foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
                {
                    var low = line.Trim().ToLowerInvariant();
                    if (low == "window" || low.StartsWith("resolution")) continue;   // ours to decide
                    kept.Add(line.TrimEnd('\r'));
                }
                while (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
                kept.Add("Window");
                kept.Add($"Resolution {WindowW} {WindowH}");

                File.WriteAllText(path, string.Join("\r\n", kept) + "\r\n");
            }
            catch (Exception e) { log($"main.ini: could not set windowed mode in {path}: {e.Message}"); }
        }

        log($"main.ini: windowed {WindowW}x{WindowH} for the copies, in {files.Count} file(s) " +
            "(the engine draws its movies and menus at the size it is told, so this is also what " +
            "stops them arriving zoomed in)");
    }

    /// <summary>Put main.ini back exactly as it was before the copies were started.</summary>
    public static void Restore(Action<string> log)
    {
        if (_original.Count == 0) return;
        int done = 0;
        foreach (var (path, text) in _original)
        {
            try { File.WriteAllText(path, text); done++; }
            catch (Exception e) { log($"main.ini: {path} could not be put back: {e.Message}"); }
        }
        _original.Clear();
        if (done > 0)
            log($"main.ini: {done} file(s) back to the mode they had before the copies " +
                "(fullscreen, the game's own resolution)");
    }
}
