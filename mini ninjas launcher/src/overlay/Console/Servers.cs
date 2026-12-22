using System.Net;
using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Mp;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Finding sessions to join, from inside the game.
/// </summary>
/// <remarks>
/// A running server writes one small JSON file per session into
/// <c>%LOCALAPPDATA%\MiniNinjasMP\servers</c> and refreshes it every couple of seconds. That is
/// how a session is found with nothing to sign up for and no central anything — the server window
/// and the Frida worker both use it, and this reads the same files.
/// <para>
/// ⚠ AN ENTRY IS A CLAIM, NOT A SESSION. A crashed server leaves its file behind, so an entry
/// older than a few beats is shown as stale, and each one is asked directly (a <c>hello</c>, which
/// the server answers with its real player count) before it is offered as something to join.
/// </para>
/// </remarks>
internal static class Servers
{
    static List<ServerEntry> _list = [];

    /// <summary>What the last LAN scan found: sessions on the OTHER computers of the home network.</summary>
    static List<ServerEntry> _lan = [];

    /// <summary>
    /// Ask the home network who is hosting -- every computer on it, this one included.
    /// </summary>
    /// <remarks>
    /// One broadcast and a short wait (<see cref="LanFinder"/>): every MiniNinjasServer answers
    /// <c>MNMP?</c> on port 27960 with its info, and the address to join is where the answer came from.
    /// <para>
    /// ⚠ THIS COMPUTER'S OWN SERVERS ARE LISTED TOO, with the home-network address the other computer
    /// joins them on. Leaving them out (the first version) made the LAN page look broken from the
    /// host's own chair -- The author: "how do i make the server show under lan?" -- and showing it is the
    /// one-computer check that the server can be found at all. The same session is on both pages
    /// then; their rows never read alike (a LAN row ends with the address) and MenuText matches
    /// whole strings only, so the two keepers never write over each other.
    /// </para>
    /// </remarks>
    public static List<ServerEntry> ScanLan()
    {
        var found = new List<ServerEntry>();
        try
        {
            foreach (var s in LanFinder.Find(700, null, out var why))
            {
                if (s.Port <= 0) continue;
                found.Add(new ServerEntry
                {
                    Id = s.Id.Length > 0 ? s.Id : s.Address, Name = s.Name, Host = s.Host, Level = s.Level,
                    Mod = s.Mod, Port = s.Port, Players = s.Players, Max = s.Max, Answered = true,
                });
            }
        }
        catch (Exception ex) { Win32.Log("lan: " + ex.Message); }
        _lan = found;
        return found;
    }

    /// <summary>A session either page has listed, by id.</summary>
    static ServerEntry? Known(string id) =>
        _list.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? _lan.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

    public static string Dir
    {
        get
        {
            var b = Environment.GetEnvironmentVariable("LOCALAPPDATA")
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(b, "MiniNinjasMP", "servers");
        }
    }

    /// <summary>
    /// Read the registry and ask every session what it is; the online servers as last heard come after them.
    /// -> what was found.
    /// </summary>
    /// <remarks>⚠ The online ones are only ASKED FOR by the page's thread (<see cref="OnlineServers.Refresh"/>): this
    /// runs on the game's own thread too, when a row is pressed.</remarks>
    public static List<ServerEntry> Scan()
    {
        var found = new List<ServerEntry>();
        try
        {
            foreach (var f in Directory.Exists(Dir) ? Directory.GetFiles(Dir, "*.json") : [])
            {
                string text;
                try { text = File.ReadAllText(f); }
                catch (IOException) { continue; }          // being rewritten; next time
                var e = new ServerEntry
                {
                    Id = Json.Str(text, "id") ?? Path.GetFileNameWithoutExtension(f),
                    Name = Json.Str(text, "name") ?? "(no name)",
                    Host = Json.Str(text, "host") ?? "127.0.0.1",
                    Level = Json.Str(text, "level") ?? "",
                    Mod = Json.Str(text, "mod") ?? "",
                    Port = Json.Int(text, "port"),
                    Players = Json.Int(text, "players"),
                    Max = Json.Int(text, "max"),
                    Beat = Json.Num(text, "beat") ?? 0,
                };
                if (e.Port <= 0) continue;

                // ⚠ ASK IT. The file says what the server last wrote; the answer says whether it
                // is still there, and a stale file is exactly what "it joined nothing" looks like.
                var reply = MpClient.Hello(e.End);
                if (reply is not null)
                {
                    e.Answered = true;
                    e.Name = Json.Str(reply, "name") ?? e.Name;
                    e.Level = Json.Str(reply, "level") ?? e.Level;
                    e.Players = Json.Int(reply, "players", e.Players);
                    e.Max = Json.Int(reply, "max", e.Max);
                }
                found.Add(e);
            }
        }
        catch (Exception ex) { Win32.Log("servers: " + ex.Message); }
        found.Sort((a, b) => a.Answered == b.Answered
            ? string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
            : (a.Answered ? -1 : 1));
        found.AddRange(OnlineServers.Last);
        _list = found;
        return found;
    }

    /// <summary>`servers` — list what is out there.</summary>
    public static void List()
    {
        OnlineServers.AskSoon();
        OnlineServers.Refresh();
        var found = Scan();
        var lan = ScanLan();
        if (OnlineServers.Problem.Length > 0) DevConsole.Log(OnlineServers.Problem);
        if (lan.Count > 0)
        {
            DevConsole.Log($"{lan.Count} session(s) on other computers:");
            foreach (var e in lan)
                DevConsole.Log($"  {e.Name}  {e.Host}:{e.Port}  {e.Players}/{e.Max}" +
                               (e.Level.Length > 0 ? $"  level {e.Level}" : "") + $"   -- `join {e.Host}:{e.Port}`");
        }
        if (found.Count == 0)
        {
            DevConsole.Log("no sessions found. Start one in the Mini Ninjas server window, or");
            DevConsole.Log("  `join <port>` / `join <host>:<port>` if you know where it is.");
            DevConsole.Log("  (looked in " + Dir + ")");
            return;
        }
        DevConsole.Log($"{found.Count} session(s):");
        for (int i = 0; i < found.Count; i++)
        {
            var e = found[i];
            DevConsole.Log($"  {i + 1}. {e.Name}  {e.Host}:{e.Port}  {e.Players}/{e.Max}" +
                           (e.Level.Length > 0 ? $"  level {e.Level}" : "") + (e.Online ? "  online" : "") +
                           (e.Answered ? "" : "   (no answer — probably gone)"));
        }
        DevConsole.Log("`join <number>` to join one.");
    }

    /// <summary>
    /// Join the session the menu's Servers page picked, and go to the level it is on.
    /// </summary>
    /// <remarks>
    /// ⚠ THE SESSION DECIDES THE LEVEL, NOT THE ENTRY. The level is written into the entry when
    /// the page is built, so a menu left open while the server moved on would load the level the
    /// session has left. The hello answer is asked for again here and wins; the entry's level is
    /// only the fallback for a session that does not answer.
    /// <para>
    /// ⚠ AND JOINING IS NOT ARRIVING. A copy sitting in the menu is not in the session's level, so
    /// the level is loaded too — the same call the `load` command makes.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Join a session and nothing else — the caller is handling the level.
    /// </summary>
    /// <remarks>
    /// ⚠ THE LEVEL IS THE MENU'S JOB WHEN THE MENU STARTED IT. A row on the Servers page is a
    /// scene pick, so the engine loads it through its own machinery; joining is the only part
    /// that is ours. Loading it here as well was the hand-rolled path that crashed.
    /// </remarks>
    /// <summary>
    /// The session with this id, or null when nothing on this machine is listening for it.
    /// </summary>
    /// <remarks>
    /// The cached list is tried first and the registry is read again when the id is not in it --
    /// a session that started after the last scan is found that way, which is the case for a row
    /// pressed moments after the server was switched on.
    /// </remarks>
    public static ServerEntry? ById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var e = Known(id);
        if (e is not null) return e;
        e = Scan().FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (e is not null) return e;
        // a LAN row pressed before the keeper's first network scan: ask the network once
        return ScanLan().FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public static void JoinOnly(string id)
    {
        var e = Known(id) ?? ById(id);
        if (e is null)
        {
            DevConsole.Log("that session is not there any more — press Refresh on the Servers page");
            Win32.Log("servers: join asked for a session that is no longer listed: " + id);
            return;
        }
        Enter(e, Options.PlayerName.Length > 0 ? Options.PlayerName : "player");
    }

    /// <summary>Into this session: an online one with a ticket, got when the session's own thread gets to it.</summary>
    static void Enter(ServerEntry e, string name) =>
        MpClient.Start($"{e.Host}:{e.Port}", name, DevConsole.Log,
                       e.Online ? (out string why) => OnlineServers.Ticket(e.Id, out why) : null);

    public static void JoinById(string id, string levelFromPage)
    {
        var found = _list.Count > 0 ? _list : Scan();
        var e = found.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (e is null)
        {
            found = Scan();
            e = found.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        }
        if (e is null)
        {
            DevConsole.Log($"that session is not there any more — press Refresh on the Servers page");
            Win32.Log("servers: join asked for a session that is no longer listed: " + id);
            return;
        }

        Enter(e, Options.PlayerName.Length > 0 ? Options.PlayerName : "player");

        var level = (e.Answered && e.Level.Length > 0 ? e.Level : levelFromPage).Trim();
        if (level.Length == 0)
        {
            Win32.Log("servers: joined, but the session named no level");
            ServersMenuPage.SayOnRow(e.Id, "joined — the session is on no level yet");
            return;
        }

        // ⚠ A SHIPPED LEVEL MUST NOT GO THROUGH THE CUSTOM PATH. Its real file is
        // C01_NinjaVillage_Main.gms, not C01.gms, and a scene slot pointed at a path with no file
        // behind it takes the game down with no message at all.
        if (Commands.Levels.TryGetValue(level, out var ix)) { GameApi.LoadLevel(ix); return; }

        if (GameApi.LoadCustomLevel(level, out var why)) return;

        // ⚠ SAY IT WHERE IT WAS CLICKED. The console is not open and the log is not on screen, so
        // without this the click simply appeared to do nothing — which is what joining a session
        // on a level this copy does not have looked like.
        Win32.Log($"servers: joined; {why}");
        ServersMenuPage.SayOnRow(e.Id, Short(level, why));
    }

    /// <summary>A row-sized version of why the level could not be loaded.</summary>
    static string Short(string level, string why) =>
        why.Contains("not installed", StringComparison.OrdinalIgnoreCase)
            ? $"joined — you do not have {level}"
            : $"joined — {why}";

    /// <summary>`join 1` / `join 7777` / `join host:7777`.</summary>
    public static void Join(string what, string name)
    {
        what = what.Trim();
        // a small number with no colon is a line from the last listing, not a port
        if (what.IndexOf(':') < 0 && int.TryParse(what, out var n) && n is >= 1 and <= 99)
        {
            if (_list.Count == 0) Scan();
            if (n > _list.Count)
            {
                DevConsole.Log($"there is no session {n} — `servers` to see the list");
                return;
            }
            var e = _list[n - 1];
            Enter(e, name);
            return;
        }
        MpClient.Start(what, name, DevConsole.Log);
    }
}
