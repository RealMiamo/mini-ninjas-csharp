namespace MiniNinjas.Overlay;

/// <summary>
/// What the launcher (or the server) asked this copy of the game to be.
/// </summary>
/// <remarks>
/// The injector forwards exactly one string to <c>OverlayStart</c>, and extending that signature
/// would mean changing the injector's argument order, which the suspended-spawn sequence depends
/// on. So the one string carries everything, as <c>key=value</c> pairs separated by <c>;</c>:
/// <code>
///   snd=C:\...\unlock.wav;second;windowed;bgplay;mp=127.0.0.1:7777;name=mia
/// </code>
/// <para>
/// ⚠ THE OLD SPELLINGS STILL WORK, because a launcher and an overlay are updated separately and a
/// mismatched pair must not lose the console: a bare path is the unlock sound (what every build
/// before this passed), and the bare word <c>-nopopup</c> still means achievements off. Anything
/// containing <c>=</c> or <c>;</c> is read as options.
/// </para>
/// </remarks>
internal static class Options
{
    /// <summary>Path to the achievement unlock sound, or null for silence.</summary>
    public static string? Sound { get; private set; }

    /// <summary>Should the achievement popup and its watcher run at all?</summary>
    public static bool Popups { get; private set; } = true;

    /// <summary>Make this copy's named kernel objects its own, so a second copy can run.</summary>
    public static bool SecondInstance { get; private set; }

    /// <summary>Force the device into a window, whatever main.ini says.</summary>
    public static bool ForceWindowed { get; private set; }

    /// <summary>Which share of the screen this copy takes, from <c>tile=1/2</c>. 0-based.</summary>
    /// <remarks>
    /// ⚠ WITHOUT THIS EVERY COPY LANDS IN THE SAME PLACE. A windowed copy is still placed by
    /// the game wherever its fullscreen window was, so two of them sit exactly on top of each
    /// other and it looks as though neither was made windowed at all.
    /// </remarks>
    public static int TileSlot { get; private set; }

    /// <summary>How many copies are sharing the screen, from <c>tile=1/2</c>. 1 means alone.</summary>
    public static int TileCount { get; private set; } = 1;

    /// <summary>Keep playing when another window is in front.</summary>
    public static bool BackgroundPlay { get; private set; }

    /// <summary><c>host:port</c> of a session to join, or empty.</summary>
    public static string Session { get; private set; } = "";

    /// <summary>
    /// The SERVER's hidden copy (heavy AI mode): it runs every samurai and is never shown as a
    /// player. Set by the server when it starts the copy, never by a player.
    /// </summary>
    public static bool Brain { get; private set; }

    /// <summary>What to call this player in a session.</summary>
    public static string PlayerName { get; private set; } = "";

    /// <summary>The string as it arrived, for the log.</summary>
    public static string Raw { get; private set; } = "";

    /// <remarks>
    /// ⚠ EVERY FIELD IS RESET FIRST. This is called once per run in the game, so leftovers could
    /// not bite there — but the self-test parses three strings in a row and the second one kept
    /// the first one's answer, which is exactly the shape of bug that would later make one of
    /// these switches look like it does nothing.
    /// </remarks>
    public static void Parse(string? s)
    {
        Sound = null;
        Popups = true;
        SecondInstance = ForceWindowed = BackgroundPlay = Brain = false;
        TileSlot = 0;
        TileCount = 1;
        Session = PlayerName = "";
        Raw = s ?? "";
        if (string.IsNullOrEmpty(s)) return;

        if (string.Equals(s, "-nopopup", StringComparison.OrdinalIgnoreCase)) { Popups = false; return; }
        if (s.IndexOf('=') < 0 && s.IndexOf(';') < 0) { Sound = s; return; }   // a bare sound path

        foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            var key = kv[0].Trim().ToLowerInvariant();
            var val = kv.Length > 1 ? kv[1].Trim() : "";
            bool on = val.Length == 0 || val is "1" or "true" or "yes" or "on";
            switch (key)
            {
                case "snd" or "sound": Sound = val.Length > 0 ? val : null; break;
                case "nopopup": Popups = !on; break;
                case "popup" or "popups": Popups = on; break;
                case "second" or "secondinstance": SecondInstance = on; break;
                case "windowed": ForceWindowed = on; break;
                case "tile":
                {
                    var bits = val.Split('/', 2);
                    if (int.TryParse(bits[0], out var slot)) TileSlot = Math.Max(0, slot);
                    if (bits.Length > 1 && int.TryParse(bits[1], out var total))
                        TileCount = Math.Clamp(total, 1, 4);
                    break;
                }
                case "bgplay" or "backgroundplay": BackgroundPlay = on; break;
                case "mp" or "session": Session = val; break;
                case "name": PlayerName = val; break;
                case "brain": Brain = on; break;
                default: Win32.Log($"options: ignoring unknown '{key}'"); break;
            }
        }
    }

    /// <summary>One line for the log, so a copy says what it was told to be.</summary>
    public static string Describe() =>
        $"popups={(Popups ? "on" : "off")} second={SecondInstance} windowed={ForceWindowed} " +
        $"tile={TileSlot + 1}/{TileCount} " +
        $"bgplay={BackgroundPlay} session={(Session.Length > 0 ? Session : "-")} " +
        $"name={(PlayerName.Length > 0 ? PlayerName : "-")}" + (Brain ? " BRAIN (the server's samurai copy)" : "");
}
