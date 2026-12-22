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

    /// <summary>
    /// <c>go</c>: once joined (<c>mp=</c>) and the main menu is up, load the session's level. The
    /// launcher's LAN button starts the game this way, so the player lands in the session's level.
    /// </summary>
    public static bool GoToLevel { get; private set; }

    /// <summary>
    /// Ninjas who are dressed as another character on this screen (<c>as=futo:tengu</c>, the launcher's Inventory): the
    /// others are to see them so too (<see cref="Mp.Costume"/>).
    /// </summary>
    public static Dictionary<string, string> Looks { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The launcher's built-in "Snowballs" mod: <c>MN_SNOWBALLS=0</c> when it is off (and in Vanilla). A game started any
    /// other way (the session server, an older launcher) keeps them.
    /// </summary>
    public static bool SnowballsOn => Environment.GetEnvironmentVariable("MN_SNOWBALLS") != "0";

    /// <summary>
    /// The launcher's built-in Vanilla Enhanced mod (<c>MN_ENHANCED=1</c>): in the game, each potion is drunk from its own
    /// model (<see cref="Console.PotionInHand"/>). Off in a game started any other way.
    /// </summary>
    public static bool EnhancedOn => Environment.GetEnvironmentVariable("MN_ENHANCED") == "1";

    /// <summary>
    /// Items still being tested (the author 2026-12-23): the Flask of Strength, Flask of Ki, Flask of Iron Skin and Shadow Step are not in a
    /// release overlay (<c>-p:ShipBuild=true</c>) -- never on, and their names and commands unknown. The Flask of Speed stays.
    /// </summary>
#if SHIP_BUILD
    public static readonly bool TestItems = false;
#else
    public static readonly bool TestItems = true;
#endif

    /// <summary>The launcher's built-in Flask of Strength mod (<c>MN_FLASK_STRENGTH=1</c>, Console/FlaskItems.cs). Off in a game started any other way.</summary>
    public static bool FlaskStrengthOn => TestItems && Environment.GetEnvironmentVariable("MN_FLASK_STRENGTH") == "1";

    /// <summary>The launcher's built-in Flask of Speed mod (<c>MN_FLASK_SPEED=1</c>). Off in a game started any other way.</summary>
    public static bool FlaskSpeedOn => Environment.GetEnvironmentVariable("MN_FLASK_SPEED") == "1";

    /// <summary>The launcher's built-in Flask of Ki mod (<c>MN_FLASK_KI=1</c>). Off in a game started any other way.</summary>
    public static bool FlaskKiOn => TestItems && Environment.GetEnvironmentVariable("MN_FLASK_KI") == "1";

    /// <summary>The launcher's built-in Flask of Iron Skin mod (<c>MN_FLASK_IRON=1</c>). Off in a game started any other way.</summary>
    public static bool FlaskIronOn => TestItems && Environment.GetEnvironmentVariable("MN_FLASK_IRON") == "1";

    /// <summary>The launcher's built-in Shadow Step mod (<c>MN_SHADOW_STEP=1</c>). Off in a game started any other way.</summary>
    public static bool ShadowStepOn => TestItems && Environment.GetEnvironmentVariable("MN_SHADOW_STEP") == "1";

    public const string SnowballsOffText = "there are no snowballs this time: the Snowballs mod is off in the launcher";

    /// <summary>
    /// Console commands the launcher wants run at the start (<c>MN_START_COMMANDS</c>, <c>;</c> between them): the
    /// settings of its Vanilla++ way of playing. Not saved anywhere: the next start without them is as before.
    /// </summary>
    public static string StartCommands => Environment.GetEnvironmentVariable("MN_START_COMMANDS") ?? "";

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
        SecondInstance = ForceWindowed = BackgroundPlay = Brain = GoToLevel = false;
        TileSlot = 0;
        TileCount = 1;
        Session = PlayerName = "";
        Looks.Clear();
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
                case "go" or "gotolevel": GoToLevel = on; break;
                case "as":
                    foreach (var look in val.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        if (look.Split(':') is [var who, var what]) Looks[who.Trim()] = what.Trim().ToLowerInvariant();
                    break;
                default: Win32.Log($"options: ignoring unknown '{key}'"); break;
            }
        }
    }

    /// <summary>One line for the log, so a copy says what it was told to be.</summary>
    public static string Describe() =>
        $"popups={(Popups ? "on" : "off")} second={SecondInstance} windowed={ForceWindowed} " +
        $"tile={TileSlot + 1}/{TileCount} " +
        $"bgplay={BackgroundPlay} session={(Session.Length > 0 ? Session : "-")} " +
        $"name={(PlayerName.Length > 0 ? PlayerName : "-")}" + (GoToLevel ? " go" : "") + (Looks.Count > 0 ? " as " + string.Join(",", Looks.Select(l => l.Key + ":" + l.Value)) : "") + (Brain ? " BRAIN (the server's samurai copy)" : "");
}
