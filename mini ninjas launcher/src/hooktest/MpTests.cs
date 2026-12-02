using MiniNinjas.Overlay;
using MiniNinjas.Overlay.Mp;

/// <summary>
/// The two pieces of the session work that can be checked without the game: the message reader
/// and the startup options.
/// </summary>
/// <remarks>
/// ⚠ A HAND-WRITTEN READER HAS TO BE HELD TO A REAL MESSAGE. The failure it invites is matching a
/// key as a substring — reading <c>"p"</c> out of <c>"pid"</c> gives a position of 2 and a session
/// where everybody stands at the origin, which looks like the position chain being wrong rather
/// than like a parser bug. So the messages below are copied from what the server actually writes
/// (<c>mini ninjas server/src/ServerCore.cs</c>) and that case is tested first.
/// </remarks>
static class MpTests
{
    public static int Fail { get; private set; }

    static void Is(bool ok, string what)
    {
        if (!ok) Fail++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
    }

    public static void Protocol()
    {
        const string joined = """
            {"t":"joined","pid":2,"key":"a1b2c3d4","level":"c01","mod":"","max":4,"levels":["c01","c02"],"tick":20}
            """;
        Is(Json.Str(joined, "t") == "joined", "t = joined");
        Is(Json.Int(joined, "pid") == 2, "pid = 2");
        Is(Json.Str(joined, "key") == "a1b2c3d4", "key reads back");
        Is(Json.Str(joined, "level") == "c01", "level = c01");
        Is(Json.Int(joined, "tick") == 20, "tick = 20");
        var levels = Json.Strings(joined, "levels");
        Is(levels.Count == 2 && levels[0] == "c01" && levels[1] == "c02", "two levels listed");

        const string snap = """
            {"t":"snap","tick":1234,"players":[{"pid":1,"name":"mia","p":[-1125.5,1073,2193.25],"h":1.57,"speed":12.5},{"pid":3,"name":"player-2"}],"more":true}
            """;
        var rows = Json.Rows(snap, "players");
        Is(rows.Count == 2, $"two rows (got {rows.Count})");
        Is(Json.Bool(snap, "more"), "more = true");
        Is(Json.Int(snap, "tick") == 1234, "the snapshot's own tick");
        if (rows.Count == 2)
        {
            Is(Json.Int(rows[0], "pid") == 1, "row 1 pid = 1");
            Is(Json.Str(rows[0], "name") == "mia", "row 1 name");
            bool got = Json.Vec3(rows[0], "p", out var x, out var y, out var z);
            Is(got && MathF.Abs(x + 1125.5f) < 0.01f && MathF.Abs(y - 1073f) < 0.01f
                   && MathF.Abs(z - 2193.25f) < 0.01f,
               $"row 1 position is the one in the message (got {x}, {y}, {z})");
            Is(MathF.Abs(Json.Num(rows[0], "h") is double h ? (float)h - 1.57f : 9f) < 0.01f,
               "row 1 heading");
            Is(!Json.Vec3(rows[1], "p", out _, out _, out _), "a row with no position says so");
            Is(Json.Int(rows[1], "pid") == 3, "row 2 pid = 3  (\"p\" did not match \"pid\")");
            Is(Json.Num(rows[1], "p") is null, "and asking for its p gives nothing, not a pid");
        }

        // an empty last packet is what prunes, so it has to parse as a snapshot with no rows
        const string empty = """{"t":"snap","tick":9,"players":[]}""";
        Is(Json.Rows(empty, "players").Count == 0 && !Json.Bool(empty, "more"),
           "an empty final snapshot has no rows and no `more`");

        Is(Json.Quote("a\"b") == "\"a\\\"b\"", "a quote in a name is escaped on the way out");
        Is(Json.F(1073.0f) == "1073", "a float goes out with a dot, not a comma");
        Is(Json.F(-0.5f) == "-0.5", "and keeps its sign");
    }

    public static void StartupOptions()
    {
        Options.Parse("second;windowed;bgplay;name=mia-2;mp=127.0.0.1:7777");
        Is(Options.SecondInstance && Options.ForceWindowed && Options.BackgroundPlay,
           "all three switches on");
        Is(Options.Session == "127.0.0.1:7777", "the session address survives its own colon");
        Is(Options.PlayerName == "mia-2", "the player name");
        Is(Options.Popups, "popups are left on when nothing says otherwise");

        // ⚠ THE TWO OLDER SPELLINGS, which a launcher that has not been rebuilt still sends. An
        // overlay that stopped understanding them would lose the console for anyone updating.
        Options.Parse("-nopopup");
        Is(!Options.Popups && Options.Sound is null, "-nopopup still means popups off");
        Options.Parse(@"C:\game\achievements\unlock.wav");
        Is(Options.Sound == @"C:\game\achievements\unlock.wav" && Options.Popups,
           "a bare path is still the unlock sound");
    }
}
