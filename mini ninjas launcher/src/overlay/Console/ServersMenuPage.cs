using System.IO.Compression;
using System.Text;
using MiniNinjas.Launcher;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Keeping the game's own Servers page up to date, in place wherever that is possible.
/// </summary>
/// <remarks>
/// The author: "cant we make reload work with out reloading the whole menu? just reload what servers are
/// showing with their information", then "remove the empty server slot button".
/// <para>
/// ⚠ WHAT A ROW SAYS CAN CHANGE; HOW MANY ROWS THERE ARE CANNOT. The menu is parsed when the
/// frontend loads, so the text of a row can be written over where it sits — and that is the
/// normal case, which costs nothing and leaves you on the page. Adding or removing a row is
/// structural: the page has to be written again and the frontend parsed afresh. So that is done
/// only when the NUMBER of sessions actually changes, which is rare, instead of carrying empty
/// rows around to avoid it.
/// </para>
/// <para>
/// ⚠ THE PAGE IN THE ZIP IS THE RECORD OF WHAT THE ROWS SAY. The overlay reads it back rather
/// than assuming, so it can find each row's text in memory however it got there — written by the
/// launcher at startup or by this class a moment ago.
/// </para>
/// </remarks>
internal static class ServersMenuPage
{
    const string MenuXml = "menu/frontend.xml";

    static readonly List<List<IntPtr>> _addr = [];
    static List<string> _written = [];

    /// <summary>
    /// How many bytes each row has, taken from the page as it was built.
    /// </summary>
    /// <remarks>
    /// ⚠ NOT THE LENGTH OF WHAT WAS LAST WRITTEN. That string may itself have been cut to fit, so
    /// measuring it shrinks the room a little more each time until nothing fits — the row and the
    /// note line both used to do this.
    /// </remarks>
    static readonly List<int> _room = [];
    static List<ServerEntry> _rows = [];
    static long _searchDue = long.MaxValue;
    static bool _running, _atMenu;

    /// <summary>Rows holding a message of their own, and until when.</summary>
    static readonly Dictionary<int, long> _holding = [];

    /// <summary>
    /// Put a message on the row for a session, for a few seconds.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PAGE IS THE ONLY PLACE THE PLAYER IS LOOKING. The log explains everything and is
    /// read by nobody mid-game, so a click that cannot do what it promised says so on the row it
    /// was clicked on. The keeper leaves that row alone until the message has been read.
    /// </remarks>
    public static void SayOnRow(string sessionId, string message)
    {
        try
        {
            int i = _rows.FindIndex(r => string.Equals(r.Id, sessionId, StringComparison.OrdinalIgnoreCase));
            if (i < 0 || i >= _addr.Count || _addr[i].Count == 0) return;
            int room = i < _room.Count ? _room[i] : _written[i].Length + 1;
            var text = ServersPage.Pad(message);
            if (text.Length > room - 1) text = text[..(room - 1)];
            foreach (var a in _addr[i]) MenuText.Write(a, text, room);
            _written[i] = text;
            _holding[i] = Environment.TickCount64 + 6000;
            Win32.Log($"servers page: row {i + 1} says \"{message}\"");
        }
        catch (Exception e) { Win32.Log("servers page: " + Where(e)); }
    }

    /// <summary>The sessions the page is currently showing, in row order.</summary>
    public static IReadOnlyList<ServerEntry> Rows => _rows;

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
    /// The frontend is loading: the page is about to be parsed again, so forget where it was.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS IS THE TRIGGER, NOT A TIMER. Searching memory is the expensive part and the only
    /// moment worth doing it is just after the menu was parsed. The menu says so itself — the
    /// scene resolver is asked for Frontend.gms — so nothing has to sweep memory during play.
    /// </remarks>
    public static void MenuLoading()
    {
        _atMenu = true;
        _searchDue = Environment.TickCount64 + 2000;        // let it finish parsing first
        _addr.Clear();
        _written.Clear();
        _room.Clear();
        _noteAddr.Clear();
        _noteWas = null;
    }

    /// <summary>A level is loading: no menu to keep up to date until it comes back.</summary>
    public static void MenuGone()
    {
        _atMenu = false;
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
                try { if (_atMenu && Environment.TickCount64 >= _searchDue) Pass(false); } catch { }
                Thread.Sleep(2500);
            }
        })
        { IsBackground = true, Name = "mn-servers-page" }.Start();
    }

    /// <summary>Refresh, pressed on the page.</summary>
    public static void RefreshNow()
    {
        new Thread(() =>
        {
            try { Pass(true); } catch (Exception e) { Win32.Log("servers page: " + Where(e)); }
        })
        { IsBackground = true, Name = "mn-servers-refresh" }.Start();
    }

    /// <summary>One round: ask what is running, then either write the rows or rebuild the page.</summary>
    static void Pass(bool forced)
    {
        var page = PageRows();
        if (page is null) return;                   // this menu has no Servers page at all

        var found = Servers.Scan();
        // ⚠ ONLY WHAT ANSWERED. A registry file outlives its process by a few seconds, and a row
        // for something that is not listening is a dead end the player cannot tell from a bug.
        _rows = [.. found.Where(e => e.Answered)];
        int want = Math.Min(_rows.Count, ServersPage.MaxRows);

        if (want != page.Count)
        {
            // ⚠ A ROW CANNOT BE CONJURED INTO A MENU THAT IS ALREADY PARSED. Showing a session
            // that has just appeared means writing the page again and having the frontend read
            // it — a visible blink back to the main menu. So it waits for a Refresh you pressed,
            // and until then the page says what changed.
            // ⚠ AN EMPTY PAGE WITH SESSIONS RUNNING IS WORTH THE RELOAD. It happens when the
            // copies were started by the server window, which knows nothing about the game's
            // menu, and a page with no rows can only ever say "press Refresh". There are no rows
            // to lose, and it happens as the menu comes up rather than under somebody's hands.
            if (!forced && page.Count == 0 && want > 0)
            {
                Win32.Log($"servers page: the page has no rows and {want} session(s) are up — writing it");
                Rebuild();
                return;
            }

            if (!forced)
            {
                int n = want - page.Count;
                Note(want == 0 ? "the server has gone - press Refresh"
                     : n > 0 ? $"{n} more server{(n == 1 ? "" : "s")} - press Refresh"
                     : "a server has gone - press Refresh");
                return;
            }
            Win32.Log($"servers page: {page.Count} row(s) on the page, {want} session(s) — writing the page again");
            Rebuild();
            return;
        }

        if (_written.Count != page.Count)
        {
            _written = page;
            _addr.Clear();
            _room.Clear();
            for (int i = 0; i < page.Count; i++) { _addr.Add([]); _room.Add(page[i].Length + 1); }
        }

        int done = 0;
        for (int i = 0; i < page.Count; i++)
        {
            var label = ServersPage.Label(new ServerRow
            {
                Id = _rows[i].Id, Name = _rows[i].Name, Level = _rows[i].Level,
                Players = _rows[i].Players, Max = _rows[i].Max,
            });

            // ⚠ A CACHED PLACE IS ONLY OURS WHILE IT HOLDS WHAT WE LAST WROTE. Anything else
            // means the menu was rebuilt under us and the address belongs to something else now.
            _addr[i].RemoveAll(a => !MenuText.Holds(a, _written[i]));
            if (_addr[i].Count == 0)
            {
                _addr[i] = MenuText.Find(_written[i]);
                if (_addr[i].Count > 0)
                    Win32.Log($"servers page: row {i + 1} found in {_addr[i].Count} place(s)");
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
            foreach (var a in _addr[i]) MenuText.Write(a, label, room);
            _written[i] = label.Length > room - 1 ? label[..(room - 1)] : label;
            done++;
        }

        if (forced || done > 0)
            Win32.Log($"servers page: {_rows.Count} session(s) written into {done} row(s) in place");
        if (done == 0 && page.Count > 0) _searchDue = Environment.TickCount64 + 10_000;
    }

    /// <summary>Write the page's note line, the same way a row is written.</summary>
    /// <remarks>
    /// ⚠ THE ROOM IS WHAT THE *FILE* SAID, NOT WHAT WAS LAST WRITTEN. Writing a shorter line used
    /// to shrink the room for good, so each message was cut shorter than the one before it until
    /// nothing fit — that is where "1 more server - pr" came from. The room is taken once, from
    /// the page as it was built, and what is currently displayed is tracked separately so the
    /// address can still be recognised.
    /// </remarks>
    static void Note(string text)
    {
        try
        {
            if (_noteRoom == 0)
            {
                var xml = MenuXmlText();
                if (xml is null) return;
                var built = ServersPage.NoteIn(xml);
                if (built is null) return;
                _noteWas = built;
                _noteRoom = built.Length + 1;
            }
            if (_noteWas is null) return;
            if (_noteAddr.Count == 0 || !_noteAddr.TrueForAll(a => MenuText.Holds(a, _noteWas)))
                _noteAddr = MenuText.Find(_noteWas);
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
            foreach (var a in _noteAddr) MenuText.Write(a, line, _noteRoom);
            _noteWas = line;
            Win32.Log($"servers page: the page says \"{line}\"");
        }
        catch (Exception e) { Win32.Log("servers page: " + Where(e)); }
    }

    static List<IntPtr> _noteAddr = [];
    static string? _noteWas;
    static int _noteRoom;

    /// <summary>What the rows in the zip's page say, or null when there is no page.</summary>
    static List<string>? PageRows()
    {
        var xml = MenuXmlText();
        if (xml is null) return null;
        if (xml.IndexOf("<Window Name=\"" + ServersPage.Window + "\"", StringComparison.Ordinal) < 0)
            return null;
        return ServersPage.RowsIn(xml);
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
    /// Write the page again with one row per session, and have the frontend read it.
    /// </summary>
    /// <remarks>
    /// ⚠ ONLY FROM A REFRESH THE PERSON PRESSED. It rewrites a file the running engine reads and
    /// then reloads the frontend, which is a blink back to the main menu — not something to do
    /// behind somebody's back, and not something to do on a timer.
    /// <para>
    /// ⚠ THE ARCHIVE IS WRITTEN BY <see cref="ZipWrite"/>, which keeps each entry's own
    /// compression: four entries of this archive are stored, the engine reads them straight out
    /// of the file, and deflating them is not survivable.
    /// </para>
    /// </remarks>
    static void Rebuild()
    {
        try
        {
            var zip = ZipPath;
            var xml = MenuXmlText();
            if (xml is null) return;

            var start = xml.IndexOf("<Window Name=\"" + ServersPage.Window + "\"", StringComparison.Ordinal);
            if (start < 0) return;
            var end = xml.IndexOf("</Window>", start, StringComparison.Ordinal);
            if (end < 0) return;
            end += "</Window>".Length;
            while (end < xml.Length && (xml[end] == '\r' || xml[end] == '\n')) end++;

            var rows = _rows.Take(ServersPage.MaxRows).Select(e => new ServerRow
            {
                Id = e.Id, Name = e.Name, Level = e.Level, Players = e.Players, Max = e.Max,
            }).ToList();

            var rebuilt = xml[..start].TrimEnd(' ', '\t') + ServersPage.Build(rows).TrimStart('\n') + xml[end..];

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
            Win32.Log($"servers page: written again with {rows.Count} row(s)");

            _addr.Clear();
            _written.Clear();
            _room.Clear();
            _noteAddr.Clear();
            _noteWas = null;
            _noteRoom = 0;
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
}
