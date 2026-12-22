using System.IO.Compression;
using System.Text;
using MiniNinjas.Launcher;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Keeping the game's own Servers and LAN pages up to date, in place wherever that is possible.
/// </summary>
/// <remarks>
/// The author: "cant we make reload work with out reloading the whole menu? just reload what servers are
/// showing with their information", then "remove the empty server slot button".
/// <para>
/// ⚠ WHAT A ROW SAYS CAN CHANGE; HOW MANY ROWS THERE ARE CANNOT. The menu is parsed when the
/// frontend loads, so the text of a row can be written over where it sits — and that is the
/// normal case, which costs nothing and leaves you on the page. Adding or removing a row is
/// structural: the page has to be written again and the frontend parsed afresh. So that is done
/// only when the sessions actually change, which is rare, instead of carrying empty rows around
/// to avoid it.
/// </para>
/// <para>
/// ⚠ THE PAGE IN THE ZIP IS THE RECORD OF WHAT THE ROWS SAY. The overlay reads it back rather
/// than assuming, so it can find each row's text in memory however it got there — written by the
/// launcher at startup or by this class a moment ago.
/// </para>
/// <para>
/// ⚠ TWO PAGES, ONE KEEPER EACH (2026-12-09): Servers lists this computer's sessions (the local
/// registry), LAN every session on the home network (a broadcast) — the author: "i dont mean a button in mod
/// launcher i mean in game like the server button". What gates every write (<see cref="StillMenu"/>) is shared,
/// and when both pages need writing again they are written together, so the menu blinks once.
/// </para>
/// </remarks>
internal static class ServersMenuPage
{
    const string MenuXml = "menu/frontend.xml";

    /// <summary>This computer's sessions, then the online ones this player may join.</summary>
    static readonly PageKeeper Local = new(ServersPage.Local, () =>
    {
        OnlineServers.Refresh();
        return [.. Servers.Scan().Where(e => e.Answered)];
    });
    static readonly PageKeeper Lan = new(ServersPage.Lan, Servers.ScanLan);
    static readonly PageKeeper[] All = [Local, Lan];

    static long _searchDue = long.MaxValue;
    static volatile bool _running, _atMenu;

    /// <summary>Bumped on every menu/level change: a pass that started before one stops writing.</summary>
    static int _gen;
    static long _levelAskedAt = -100_000;
    static long _toldIgnored;
    static int _round;

    /// <summary>The page was written again by itself once in this game (see <see cref="PageKeeper.Pass"/>).</summary>
    static bool _filledOnce;

    /// <summary>The timer's pass and a Refresh must not both decide to write the page.</summary>
    static readonly object _passLock = new();

    /// <summary>
    /// May this pass still write into the game's memory? Asked right before EVERY write.
    /// </summary>
    /// <remarks>
    /// ⚠ THE LEVEL-CHANGE CRASH (2026-12-09, both copies, C09 -> C08): AV 0x438672 in the engine's string
    /// table lookup (0x438620, table 0x867910) -- a chain link read "epic", from our row text "Mini Ninjas
    /// epic ...". A pass had run IN THE LEVEL ("row 1 found in 3 place(s)", the other copy "7 place(s)"):
    /// with the frontend freed, every copy of the old row text the search finds is a leftover in freed
    /// memory the level has taken over, and writing the new row over them corrupted whatever lives there
    /// now -- found when the next level load walked the table. A pass reaches its writes after a network
    /// scan that takes seconds, so a check at its start is not enough: the menu must still be up (no
    /// player), and no menu/level change may have happened since the pass began.
    /// </remarks>
    static bool StillMenu(int gen) => _atMenu && Volatile.Read(ref _gen) == gen && GameApi.Player() == IntPtr.Zero;

    /// <summary>
    /// Put a message on the row for a session, for a few seconds — on whichever page shows it.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PAGE IS THE ONLY PLACE THE PLAYER IS LOOKING. The log explains everything and is
    /// read by nobody mid-game, so a click that cannot do what it promised says so on the row it
    /// was clicked on. The keeper leaves that row alone until the message has been read.
    /// </remarks>
    public static void SayOnRow(string sessionId, string message)
    {
        // ⚠ EVERY PAGE THAT SHOWS IT: this computer's own server is on both, and the press does not
        // say which page it came from (the row names are the same). Only one page is on screen.
        foreach (var k in All) k.SayOnRow(sessionId, message);
    }

    /// <summary>The sessions the Servers page is currently showing, in row order.</summary>
    public static IReadOnlyList<ServerEntry> Rows => Local.Shown;

    static string GameDir
    {
        get
        {
            try
            {
                var exe = Environment.ProcessPath;
                return exe is null ? Environment.CurrentDirectory : Path.GetDirectoryName(exe)!;
            }
            catch { return Environment.CurrentDirectory; }
        }
    }

    static string ZipPath => Path.Combine(GameDir, "Scenes", "frontend.zip");

    /// <summary>
    /// The frontend is loading: the pages are about to be parsed again, so forget where they were.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS IS THE TRIGGER, NOT A TIMER. Searching memory is the expensive part and the only
    /// moment worth doing it is just after the menu was parsed. The menu says so itself — the
    /// scene resolver is asked for Frontend.gms — so nothing has to sweep memory during play.
    /// </remarks>
    public static void MenuLoading()
    {
        // ⚠ NOT WHILE A LEVEL IS UP OR LOADING: a level asks for the frontend too (its pause menu), and
        // re-arming then sent a pass into the level's memory (see StillMenu)
        long now = Environment.TickCount64;
        if (GameApi.Player() != IntPtr.Zero || now - _levelAskedAt < 20_000)
        {
            Interlocked.Increment(ref _gen);
            if (now - _toldIgnored > 60_000)
            {
                _toldIgnored = now;
                Win32.Log("servers page: the frontend was asked for while a level is up or loading -- the page is left alone");
            }
            return;
        }
        Interlocked.Increment(ref _gen);
        _atMenu = true;
        _round = 0;
        _searchDue = Environment.TickCount64 + 2000;        // let it finish parsing first
        OnlineServers.AskSoon();
        foreach (var k in All) k.Forget();
    }

    /// <summary>A level is loading: no menu to keep up to date until it comes back.</summary>
    public static void MenuGone()
    {
        _atMenu = false;
        _levelAskedAt = Environment.TickCount64;
        Interlocked.Increment(ref _gen);
        _searchDue = long.MaxValue;
    }

    public static void Start()
    {
        if (_running) return;
        _running = true;
        new Thread(() =>
        {
            while (true)
            {
                try { if (_atMenu && Environment.TickCount64 >= _searchDue) Pass(null); } catch { }
                Thread.Sleep(2500);
            }
        })
        { IsBackground = true, Name = "mn-servers-page" }.Start();
    }

    /// <summary>Refresh, pressed on the Servers page (<paramref name="lan"/> false) or the LAN page.</summary>
    public static void RefreshNow(bool lan)
    {
        if (!lan) OnlineServers.AskSoon();
        new Thread(() =>
        {
            try { Pass(lan ? Lan : Local); } catch (Exception e) { Win32.Log("servers page: " + Where(e)); }
        })
        { IsBackground = true, Name = "mn-servers-refresh" }.Start();
    }

    /// <summary>One round: each page asks what is running, then writes its rows or asks to be rebuilt.</summary>
    /// <param name="forced">The page whose Refresh was pressed, or null for the timer.</param>
    static void Pass(PageKeeper? forced)
    {
        lock (_passLock)
        {
            int gen = Volatile.Read(ref _gen);
            if (!StillMenu(gen)) return;            // a Refresh can only be pressed on the menu
            var xml = MenuXmlText();
            if (xml is null) return;
            _round++;

            var rebuild = new List<PageKeeper>();
            foreach (var k in All)
            {
                // ⚠ THE NETWORK IS ASKED EVERY OTHER ROUND: a broadcast and most of a second's wait,
                // for a page that may never be opened. The first round always asks (an empty LAN page
                // with a server out there is written as the menu comes up), and its Refresh asks at once.
                if (k == Lan && forced != Lan && (_round & 1) == 0) continue;
                if (k.Pass(gen, xml, forced == k)) rebuild.Add(k);
                if (!StillMenu(gen)) return;
            }
            if (rebuild.Count > 0 && StillMenu(gen)) Rebuild(gen, rebuild);
        }
    }

    /// <summary>The menu XML out of the game's own frontend archive.</summary>
    static string? MenuXmlText()
    {
        try
        {
            var zip = ZipPath;
            if (!File.Exists(zip)) return null;
            using var z = ZipFile.OpenRead(zip);
            var entry = z.GetEntry(MenuXml);
            if (entry is null) return null;
            using var r = new StreamReader(entry.Open(), Encoding.UTF8);
            return r.ReadToEnd();
        }
        catch (Exception e) { Win32.Log("servers page: " + e.Message); return null; }
    }

    /// <summary>
    /// Write the pages again with one row per session, and have the frontend read them.
    /// </summary>
    /// <remarks>
    /// ⚠ ONLY FROM A REFRESH THE PERSON PRESSED, or an empty page with something to show. It
    /// rewrites a file the running engine reads and then reloads the frontend, which is a blink back
    /// to the main menu — not something to do behind somebody's back, and not on a timer.
    /// <para>
    /// ⚠ THE ARCHIVE IS WRITTEN BY <see cref="ZipWrite"/>, which keeps each entry's own
    /// compression: four entries of this archive are stored, the engine reads them straight out
    /// of the file, and deflating them is not survivable.
    /// </para>
    /// </remarks>
    static void Rebuild(int gen, List<PageKeeper> which)
    {
        try
        {
            var zip = ZipPath;
            var xml = MenuXmlText();
            if (xml is null) return;

            var rebuilt = xml;
            foreach (var k in which) rebuilt = k.WithPage(rebuilt);
            if (rebuilt == xml) return;
            if (!StillMenu(gen)) return;

            var items = new List<ZipWrite.Item>();
            using (var z = ZipFile.OpenRead(zip))
                foreach (var e in z.Entries)
                {
                    byte[] data;
                    if (e.FullName == MenuXml) data = Encoding.UTF8.GetBytes(rebuilt);
                    else
                    {
                        using var ms = new MemoryStream();
                        using (var src = e.Open()) src.CopyTo(ms);
                        data = ms.ToArray();
                    }
                    items.Add(new ZipWrite.Item(e.FullName, data, e.CompressedLength >= e.Length));
                }

            ZipWrite.Write(zip, items);
            Win32.Log("servers page: written again -- "
                      + string.Join(", ", which.Select(k => $"{k.Kind.Title} {k.RowsToWrite} row(s)")));

            foreach (var k in All) k.Forget();
            GameApi.LoadLevel(1);               // the frontend, read afresh
        }
        catch (Exception e) { Win32.Log("servers page: " + Where(e)); }
    }

    /// <summary>
    /// An exception with enough of itself to be findable.
    /// </summary>
    /// <remarks>
    /// Logging only the message turned a real fault into the single word
    /// "Arg_NullReferenceException" in the log -- true, and useless. The type and the top of the
    /// stack cost nothing and say which line it was.
    /// </remarks>
    static string Where(Exception e)
    {
        var at = (e.StackTrace ?? "").Split('\n');
        var top = at.Length > 0 ? at[0].Trim() : "";
        return e.GetType().Name + ": " + e.Message + (top.Length > 0 ? "  " + top : "");
    }

    /// <summary>One page: where its sessions come from, and where its rows sit in memory.</summary>
    sealed class PageKeeper(ServersPageKind kind, Func<List<ServerEntry>> scan)
    {
        public readonly ServersPageKind Kind = kind;
        readonly Func<List<ServerEntry>> _scan = scan;

        readonly List<List<IntPtr>> _addr = [];
        List<string> _written = [];

        /// <summary>
        /// How many bytes each row has, taken from the page as it was built.
        /// </summary>
        /// <remarks>
        /// ⚠ NOT THE LENGTH OF WHAT WAS LAST WRITTEN. That string may itself have been cut to fit, so
        /// measuring it shrinks the room a little more each time until nothing fits — the row and the
        /// note line both used to do this.
        /// </remarks>
        readonly List<int> _room = [];

        /// <summary>The session on each row of the page as parsed, in row order.</summary>
        List<ServerEntry> _shown = [];

        /// <summary>What the last scan found: what a rebuild writes.</summary>
        List<ServerEntry> _found = [];

        /// <summary>Rows holding a message of their own, and until when.</summary>
        readonly Dictionary<int, long> _holding = [];

        List<IntPtr> _noteAddr = [];
        string? _noteWas;
        int _noteRoom;
        bool _saidProblem;

        /// <summary>A row that could not be found in memory is not searched for again before this.</summary>
        long _findDue;

        string Name => Kind.Title + " page";

        public IReadOnlyList<ServerEntry> Shown => _shown;
        public int RowsToWrite => Math.Min(_found.Count, ServersPage.MaxRows);

        public void Forget()
        {
            _addr.Clear();
            _written.Clear();
            _room.Clear();
            _holding.Clear();
            _noteAddr.Clear();
            _noteWas = null;
            _noteRoom = 0;
            _findDue = 0;
        }

        string Label(ServerEntry e) => ServersPage.Label(RowOf(e));

        // ⚠ AN ONLINE ROW SAYS SO, for the reader and for MenuText: it finds a row by its whole text, so it must never
        // read the same as a row of this computer's
        ServerRow RowOf(ServerEntry e) => new()
        {
            Id = e.Id, Name = e.Name, Level = e.Level, Players = e.Players, Max = e.Max,
            Host = Kind.ShowsHost ? e.Host : e.Online ? "online" : "",
        };

        /// <summary>The menu XML with this page written again from the last scan.</summary>
        public string WithPage(string xml)
        {
            var start = xml.IndexOf("<Window Name=\"" + Kind.Window + "\"", StringComparison.Ordinal);
            if (start < 0) return xml;
            var end = xml.IndexOf("</Window>", start, StringComparison.Ordinal);
            if (end < 0) return xml;
            end += "</Window>".Length;
            while (end < xml.Length && (xml[end] == '\r' || xml[end] == '\n')) end++;

            var rows = _found.Take(ServersPage.MaxRows).Select(RowOf).ToList();
            return xml[..start].TrimEnd(' ', '\t') + ServersPage.Build(rows, Kind).TrimStart('\n') + xml[end..];
        }

        /// <summary>
        /// Ask what is running and write the rows in place. -> true when the page has to be written again.
        /// </summary>
        public bool Pass(int gen, string xml, bool forced)
        {
            if (xml.IndexOf("<Window Name=\"" + Kind.Window + "\"", StringComparison.Ordinal) < 0)
                return false;                       // this menu has no such page
            var page = ServersPage.Rows(xml, Kind);

            var found = _scan();
            // ⚠ THE SCAN TAKES SECONDS: the level may have started loading meanwhile (see StillMenu)
            if (!StillMenu(gen)) { Win32.Log($"{Name}: a level started while the servers were asked -- nothing written"); return false; }
            _found = found;
            int want = Math.Min(found.Count, ServersPage.MaxRows);

            // ⚠ A ROW IS A SESSION, NOT A POSITION. Its scene name carries the session's id, and that
            // is what a press joins — so a row may only be written over with the session it already
            // names. Same count, different sessions (one stopped, another started) used to rewrite the
            // text while the press still joined the one that had gone.
            var shown = new List<ServerEntry>();
            foreach (var (scene, _) in page)
            {
                var id = ServersPage.IdIn(scene);
                var e = id.Length == 0 ? null
                      : found.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
                if (e is null) break;
                shown.Add(e);
            }

            if (shown.Count != page.Count || want != page.Count)
            {
                // ⚠ A ROW CANNOT BE CONJURED INTO A MENU THAT IS ALREADY PARSED. Showing a session
                // that has just appeared means writing the page again and having the frontend read
                // it — a visible blink back to the main menu. So it waits for a Refresh you pressed,
                // and until then the page says what changed.
                // ⚠ AN EMPTY PAGE WITH SESSIONS RUNNING IS WORTH THE RELOAD. It happens when the
                // copies were started by the server window, which knows nothing about the game's
                // menu — and on EVERY launch for the LAN page, which the launcher writes empty. A page
                // with no rows can only ever say "press Refresh"; there are no rows to lose, and it
                // happens as the menu comes up rather than under somebody's hands.
                if (!forced && page.Count == 0 && want > 0)
                {
                    Win32.Log($"{Name}: the page has no rows and {want} session(s) are up — writing it");
                    return true;
                }

                // ⚠ AND ONCE FOR THE ONLINE ONES. The launcher writes this computer's sessions on the page and knows no
                // online ones, so with one of each up the page came up without the online row and said nothing about
                // it (a page with rows has no note line). The first look after the menu comes up puts it right: the
                // same blink as above, once in a game, never later under somebody's hands.
                if (!forced && !_filledOnce && _round == 1
                    && found.Exists(e => e.Online && !page.Exists(r => string.Equals(ServersPage.IdIn(r.Scene), e.Id, StringComparison.OrdinalIgnoreCase))))
                {
                    _filledOnce = true;
                    Win32.Log($"{Name}: online servers are up that the page doesn't have — writing it");
                    return true;
                }

                if (!forced)
                {
                    int n = want - page.Count;
                    Note(gen, xml, want == 0 ? "the server has gone - press Refresh"
                         : n > 0 ? $"{n} more server{(n == 1 ? "" : "s")} - press Refresh"
                         : n < 0 ? "a server has gone - press Refresh"
                         : "the servers have changed - press Refresh");
                    return false;
                }
                Win32.Log($"{Name}: {page.Count} row(s) on the page, {want} session(s) — writing the page again");
                return true;
            }

            _shown = shown;
            if (_written.Count != page.Count)
            {
                // ⚠ THE FILE SAYS &amp;, MEMORY SAYS &: search for what the screen shows
                _written = page.ConvertAll(r => ServersPage.Unesc(r.Text));
                _addr.Clear();
                _room.Clear();
                for (int i = 0; i < page.Count; i++) { _addr.Add([]); _room.Add(_written[i].Length + 1); }
            }

            int done = 0;
            for (int i = 0; i < page.Count; i++)
            {
                var label = Label(_shown[i]);

                // ⚠ A CACHED PLACE IS ONLY OURS WHILE IT HOLDS WHAT WE LAST WROTE. Anything else
                // means the menu was rebuilt under us and the address belongs to something else now.
                _addr[i].RemoveAll(a => !MenuText.Holds(a, _written[i]));
                if (_addr[i].Count == 0)
                {
                    if (!StillMenu(gen)) return false;
                    if (Environment.TickCount64 < _findDue) continue;
                    _addr[i] = MenuText.Find(_written[i]);
                    if (_addr[i].Count > 0)
                        Win32.Log($"{Name}: row {i + 1} found in {_addr[i].Count} place(s)");
                }
                if (_addr[i].Count == 0) continue;

                // a row that is saying something of its own keeps saying it until it has been read
                if (_holding.TryGetValue(i, out var until) && Environment.TickCount64 < until) continue;
                _holding.Remove(i);

                // ⚠ DON'T WRITE WHAT IS ALREADY THERE. The pass runs every couple of seconds and the
                // text usually has not changed; writing anyway is pointless churn in memory the
                // engine is using, for no visible difference.
                if (label == _written[i]) { done++; continue; }

                // ⚠ THE ROOM IS WHAT THE LAUNCHER WROTE, not a width of our own: that string is the
                // engine's and its size was decided when the menu was parsed.
                int room = _room[i];
                var was = _written[i];
                foreach (var a in _addr[i])
                    if (StillMenu(gen) && MenuText.Holds(a, was)) MenuText.Write(a, label, room);
                _written[i] = label.Length > room - 1 ? label[..(room - 1)] : label;
                done++;
            }

            // an empty page that should have had online servers says why
            if (Kind == ServersPage.Local && page.Count == 0 && (OnlineServers.Problem.Length > 0 || _saidProblem))
            {
                _saidProblem = OnlineServers.Problem.Length > 0;
                Note(gen, xml, _saidProblem ? OnlineServers.Problem : Kind.EmptyNote);
            }

            if (forced || done > 0)
                Win32.Log($"{Name}: {found.Count} session(s) written into {done} row(s) in place");
            if (done == 0 && page.Count > 0) _findDue = Environment.TickCount64 + 10_000;
            return false;
        }

        /// <summary>Put a message on this page's row for a session. -> false when this page does not show it.</summary>
        public bool SayOnRow(string sessionId, string message)
        {
            try
            {
                int i = _shown.FindIndex(r => string.Equals(r.Id, sessionId, StringComparison.OrdinalIgnoreCase));
                if (i < 0) return false;
                int gen = Volatile.Read(ref _gen);
                if (!StillMenu(gen)) return true;               // see StillMenu: never into a level's memory
                if (i >= _addr.Count || _addr[i].Count == 0) return true;
                int room = i < _room.Count ? _room[i] : _written[i].Length + 1;
                var text = ServersPage.Pad(message);
                if (text.Length > room - 1) text = text[..(room - 1)];
                var was = _written[i];
                foreach (var a in _addr[i])
                    if (StillMenu(gen) && MenuText.Holds(a, was)) MenuText.Write(a, text, room);
                _written[i] = text;
                _holding[i] = Environment.TickCount64 + 6000;
                Win32.Log($"{Name}: row {i + 1} says \"{message}\"");
            }
            catch (Exception e) { Win32.Log($"{Name}: " + Where(e)); }
            return true;
        }

        /// <summary>Write the page's note line, the same way a row is written.</summary>
        /// <remarks>
        /// ⚠ THE ROOM IS WHAT THE *FILE* SAID, NOT WHAT WAS LAST WRITTEN. Writing a shorter line used
        /// to shrink the room for good, so each message was cut shorter than the one before it until
        /// nothing fit — that is where "1 more server - pr" came from. The room is taken once, from
        /// the page as it was built, and what is currently displayed is tracked separately so the
        /// address can still be recognised.
        /// </remarks>
        void Note(int gen, string xml, string text)
        {
            try
            {
                if (!StillMenu(gen)) return;
                if (_noteRoom == 0)
                {
                    var built = ServersPage.NoteIn(xml, Kind);
                    if (built is null) return;
                    _noteWas = ServersPage.Unesc(built);
                    _noteRoom = _noteWas.Length + 1;
                }
                if (_noteWas is null) return;
                if (_noteAddr.Count == 0 || !_noteAddr.TrueForAll(a => MenuText.Holds(a, _noteWas)))
                {
                    if (!StillMenu(gen)) return;
                    _noteAddr = MenuText.Find(_noteWas);
                }
                if (_noteAddr.Count == 0) return;

                var line = ServersPage.PadCentre(text);
                if (line == _noteWas) return;                    // it already says that
                // cut at a word, never mid-word: "1 more server - pr" is how that reads otherwise
                if (line.Length > _noteRoom - 1)
                {
                    line = line[..(_noteRoom - 1)];
                    int space = line.LastIndexOf(' ');
                    if (space > 8) line = line[..space];
                }
                var noteWas = _noteWas;
                foreach (var a in _noteAddr)
                    if (StillMenu(gen) && MenuText.Holds(a, noteWas)) MenuText.Write(a, line, _noteRoom);
                _noteWas = line;
                Win32.Log($"{Name}: the page says \"{line}\"");
            }
            catch (Exception e) { Win32.Log($"{Name}: " + Where(e)); }
        }
    }
}
