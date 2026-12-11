namespace MiniNinjas.Launcher;

/// <summary>One session, as both the launcher and the overlay need to describe it.</summary>
public sealed class ServerRow
{
    public string Id = "", Name = "", Level = "";
    public int Players, Max;

    /// <summary>The computer it runs on, shown at the end of a LAN row; empty on the Servers page.</summary>
    public string Host = "";
}

/// <summary>
/// Which of the two pages: the Servers page (sessions on THIS computer) or the LAN page (every session
/// on the home network, this computer's included, with the address to join it on). Same page, same
/// rows, same join -- only where the sessions come from differs.
/// </summary>
/// <remarks>
/// The author: "i dont mean a button in mod launcher i mean in game like the server button" -- so the LAN
/// page is the Servers page again, under its own button.
/// <para>
/// ⚠ EVERYTHING THAT IS SEARCHED FOR IN MEMORY DIFFERS BETWEEN THE TWO: the note line and (through
/// the host at the end of a LAN row) the rows. The overlay finds a row by its text, so two pages
/// saying the same thing would each write over the other.
/// </para>
/// </remarks>
public sealed class ServersPageKind
{
    public required string Window, Title, RefreshScene, ButtonText, EmptyNote;

    /// <summary>Rows end with the address of the computer the session is on.</summary>
    public bool ShowsHost;
}

/// <summary>
/// The Servers page, in the game's own menu — written here so both halves write the same page.
/// </summary>
/// <remarks>
/// It is the game's own UI, not something drawn over it: a Window of menu entries, exactly like
/// the Custom levels page beside it. The author: "your supposed too use the ingame ui like it was in
/// python not an overlay you allready have the design dont re do it."
/// <para>
/// ⚠ THE PAGE IS PARSED ONCE, WHEN THE FRONTEND LOADS. That is why there is a Refresh entry: a
/// menu cannot re-read itself, so Refresh is the overlay's cue to write this page again with
/// whatever is running now and have the frontend parsed afresh. Everything else about the page is
/// ordinary menu XML.
/// </para>
/// <para>
/// ⚠ THE ENTRIES ARE <c>LoadScene</c> ELEMENTS CARRYING NAMES NO SCENE HAS. That is the only way
/// a menu element can say something to us: the overlay recognises the name, acts on it, and drops
/// the load. The names live here so the two sides cannot drift apart.
/// </para>
/// </remarks>
public static class ServersPage
{
    public const string Window = "ServersMenu";
    public const string RefreshScene = "MP_Servers_Refresh";

    public const string LanWindow = "LanMenu";
    public const string LanRefreshScene = "MP_Lan_Refresh";

    /// <summary>Sessions on this computer, from the local registry.</summary>
    public static readonly ServersPageKind Local = new()
    {
        Window = Window, Title = "Servers", RefreshScene = RefreshScene, ButtonText = "Servers",
        EmptyNote = "No servers running - press Refresh",
    };

    /// <summary>Every session on the home network, found by a broadcast.</summary>
    public static readonly ServersPageKind Lan = new()
    {
        Window = LanWindow, Title = "LAN", RefreshScene = LanRefreshScene, ButtonText = "LAN",
        EmptyNote = "No servers found on your network - press Refresh", ShowsHost = true,
    };

    /// <summary>A row's scene name: <c>MP_Slot_00</c>. Fixed, so the row never has to be rewritten.</summary>
    public const string SlotPrefix = "MP_Slot_";

    /// <summary>A row's scene name begins with this and then says which session it is.</summary>
    public const string JoinPrefix = "MP_Join_";

    /// <summary>
    /// The most rows the page will show, and how wide a row's text is.
    /// </summary>
    /// <remarks>
    /// ⚠ THE WIDTH IS FIXED SO A ROW CAN BE REWRITTEN IN PLACE. The menu is parsed once when the
    /// frontend loads; what a row SAYS can be written over afterwards, but only within the space
    /// the text already has. Every row is therefore padded to the same width, whatever is in it.
    /// <para>
    /// The COUNT is not fixed: a page carries one row per session and no empty ones. Adding or
    /// removing a row is structural, so it needs the menu rebuilt — which is why that only
    /// happens when the number of sessions actually changes.
    /// </para>
    /// </remarks>
    public const int MaxRows = 8;
    public const int LabelWidth = 50;

    /// <summary>
    /// What a row says before the overlay has filled it in.
    /// </summary>
    /// <remarks>
    /// ⚠ UNIQUE PER ROW, AND AS WIDE AS A ROW WILL EVER NEED. The overlay finds a row by
    /// searching for exactly this text and can never write more than the room the engine gave
    /// it, so the placeholder reserves that room.
    /// <para>
    /// ⚠ PADDED WITH DOTS, NOT SPACES. A run of trailing spaces overflows the engine's own line
    /// table for a text block and the game trips its bounds check.
    /// </para>
    /// </remarks>
    public static string Placeholder(int slot) =>
        ("free slot " + (slot + 1) + " ").PadRight(LabelWidth, '.');

    /// <summary>
    /// A row's scene name on an OLD page: <c>MP_Slot_00</c>, a bare row number.
    /// </summary>
    /// <remarks>
    /// ⚠ KEPT ONLY SO AN ALREADY-WRITTEN PAGE STILL WORKS. A row number says nothing about
    /// which session it is, so a press had to look the session up by its position in a list the
    /// keeper rescans every couple of seconds -- and when that list was empty, a different length
    /// or in a different order, the press found no session and was dropped. Nothing happened,
    /// which is what "cant click on it too join" looks like. New pages use the name below.
    /// </remarks>
    public static string Scene(int slot) => SlotPrefix + slot.ToString("00");

    /// <summary>
    /// A row's scene name: <c>MP_Join_&lt;session id&gt;@&lt;level&gt;</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ THE ROW SAYS WHICH SESSION IT IS. This is how the Python version did it, and the
    /// reason it never mispicked: everything the press needs is in the name the engine hands
    /// back, so no list has to exist, be in order, or be up to date.
    /// <para>
    /// ⚠ AND THE LEVEL IN IT IS ONLY THE FALLBACK. It is baked in when the page is written,
    /// so a page left open while the server moved on carries a level the session has left; the
    /// session's own answer wins when it gives one.
    /// </para>
    /// </remarks>
    public static string Scene(ServerRow r) =>
        JoinPrefix + Safe(r.Id) + "@" + Safe(r.Level.Trim());

    /// <summary>
    /// Drop what cannot go in a scene name: the separator itself, and the characters that would
    /// not survive the XML attribute the name sits in.
    /// </summary>
    static string Safe(string? t) =>
        new([.. (t ?? "").Where(c => c is not ('@' or '"' or '<' or '>' or '&'))]);

    /// <summary>
    /// The same width, but with the padding shared evenly on both sides.
    /// </summary>
    /// <remarks>
    /// ⚠ A CENTRED LINE MUST BE PADDED ON BOTH SIDES. The menu centres what it is given, so a
    /// short line padded only on the right is centred INCLUDING that padding and sits visibly
    /// left of where it belongs. Rows keep their left-aligned columns — they are all the same
    /// width, so they stay aligned with each other — but a line on its own is centred properly.
    /// </remarks>
    /// <summary>The note line. Centred by the menu itself, so it carries no padding either.</summary>
    public static string PadCentre(string text) => Pad(text);

    /// <summary>Every label is this wide, so one can be written over another.</summary>
    /// <summary>
    /// A label, at most as wide as a row allows — and never padded with spaces.
    /// </summary>
    /// <remarks>
    /// ⚠ DO NOT PAD WITH SPACES. The engine lays a menu entry out as a ZTextBlock, and its line
    /// table holds twelve entries; a label carrying a run of trailing spaces overflows it and the
    /// game trips its own bounds check (an int3 at 0x56B597) the next time the menu is built.
    /// That is the crash that looked like "the Servers button crashes".
    /// </remarks>
    public static string Pad(string text)
    {
        text = text.TrimEnd();
        return text.Length > LabelWidth ? text[..LabelWidth] : text;
    }

    /// <summary>
    /// One session as a row: its name, who is in it, and the level it is on.
    /// </summary>
    /// <remarks>
    /// ⚠ THE LEVEL IS WHAT YOU ARE CHOOSING BETWEEN, so it is named, not abbreviated away: the
    /// name gets 18 characters and the level keeps the rest. A session that has not been given a
    /// level says so rather than showing a dash nobody can read a meaning into.
    /// </remarks>
    public static string Label(ServerRow r)
    {
        // ⚠ the name is padded to a column width, but the LABEL is trimmed: the columns line up
        // between rows while no row ends in spaces
        var name = r.Name.Length > 16 ? r.Name[..16] : r.Name.PadRight(16);
        var count = $"{r.Players}/{r.Max}";
        var level = r.Level.Trim().Length > 0 ? r.Level.Trim() : "no level set";
        // a LAN row says which computer: two PCs both running "Mini Ninjas" must not look alike
        var host = r.Host.Trim();

        // ⚠ THE LEVEL GETS WHAT IS LEFT. It is the thing being chosen between, so the name gives
        // way to it rather than the other way round.
        int room = LabelWidth - name.Length - count.Length - 3 - (host.Length > 0 ? host.Length + 2 : 0);
        if (level.Length > room && room > 1) level = level[..room];
        return Pad(host.Length > 0 ? $"{name} {count}  {level}  {host}" : $"{name} {count}  {level}");
    }

    static string Esc(string? t) => (t ?? "")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>
    /// Attribute text as the engine holds it in memory: what the overlay searches for.
    /// </summary>
    /// <remarks>
    /// ⚠ THE FILE SAYS <c>&amp;amp;</c>, THE SCREEN SAYS <c>&amp;</c>. A server named "Tom &amp; the author"
    /// was searched for with the escape in it and its row was never found.
    /// </remarks>
    public static string Unesc(string t) => t
        .Replace("&quot;", "\"").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");

    /// <summary>The session id in a row's scene name (<c>MP_Join_&lt;id&gt;@&lt;level&gt;</c>), or "" for an old slot row.</summary>
    public static string IdIn(string scene)
    {
        if (!scene.StartsWith(JoinPrefix, StringComparison.OrdinalIgnoreCase)) return "";
        var tail = scene[JoinPrefix.Length..];
        int at = tail.IndexOf('@');
        return at >= 0 ? tail[..at] : tail;
    }

    const int RowH = 32;

    /// <summary>Where the entries start, measured off the shipped pages.</summary>
    const int GroupY = 135;

    /// <summary>The main menu's own entry, which opens the page.</summary>
    public static string Button => ButtonFor(Local);

    public static string ButtonFor(ServersPageKind kind) =>
        $"<GuiElement Type=\"OpenWindow\" Window=\"{kind.Window}\" Text=\"{Esc(kind.ButtonText)}\" Template=\"CenteredMenuTextEntry\" />";

    /// <summary>The whole &lt;Window&gt; block, ready to splice into the menu XML.</summary>
    /// <param name="rows">
    /// What to show at launch. The overlay rewrites these in place afterwards, so this is only
    /// the first thing seen — and an empty list is perfectly normal.
    /// </param>
    public static string Build(IReadOnlyList<ServerRow> rows) => Build(rows, Local);

    public static string Build(IReadOnlyList<ServerRow> rows, ServersPageKind kind)
    {
        var entries = new List<string>
        {
            // first, so it is where the hand already is when the page has nothing on it
            $"<GuiElement Type=\"LoadScene\" Scene=\"{kind.RefreshScene}\" Text=\"Refresh\" Template=\"CenteredMenuTextEntry\" />",
        };

        int shown = Math.Min(rows.Count, MaxRows);
        for (int i = 0; i < shown; i++)
            entries.Add($"<GuiElement Type=\"LoadScene\" Scene=\"{Esc(Scene(rows[i]))}\" Text=\"{Esc(Label(rows[i]))}\""
                        + " Template=\"CenteredMenuTextEntry\" />");

        // ⚠ A LINE, NOT A ROW, and outside the group: a TextBlock put among the entries of a
        // Navigation="Vertical" group is drawn at the group's own origin, on top of the first
        // entry. It is always present so the overlay can write over it later.
        // ⚠ NO LINE AT ALL WHEN THERE ARE SERVERS TO SHOW. The rows are the page, and
        // a standing sentence under them is clutter. The author: "remove the refresh text that you
        // added just now for no reason."
        //
        // ⚠ SO THERE IS NOTHING TO WRITE OVER IN THAT CASE EITHER, which is fine: the
        // only thing the line carried was a count that had changed, and a page that lists
        // what is running does not need to say so. It stays for the two cases where the line
        // IS the answer -- nothing running, and more servers than fit -- and those carry
        // their own room in real words, because Pad() trims and trailing spaces would shove
        // a centred line off to the left.
        var note = rows.Count == 0 ? kind.EmptyNote
                 : rows.Count > MaxRows ? $"and {rows.Count - MaxRows} more - press Refresh to see them"
                 : "";

        int inGroup = entries.Count + 1;                     // + Back
        int noteY = GroupY + inGroup * RowH + 6;
        int h = Math.Max(96, (inGroup + 1) * RowH + 24);

        var body = string.Join("\n", entries.Select(e => "      " + e));
        var noteXml = note.Length == 0 ? "" :
            $"\n    <GuiElement Type=\"TextBlock\" Text=\"{Esc(note)}\" Link=\"False\" Font=\"Text\""
            + $" AlignH=\"Center\" ColorSet=\"White\" X=\"0\" Y=\"{noteY}\" Shadow=\"True\"/>";

        return $"""
          <Window Name="{kind.Window}" LocaleBasePath="" Template="WindowDefault">
            <GuiElement Type="TextBlock" Text="{Esc(kind.Title)}" Link="False" Font="BigText" AlignH="Center" ColorSet="White" X="0" Y="80" Shadow="True"/>
            <GuiElement Type="Frame" Frame="MenuBackground" AlignH="Center" ColorSet="White" Priority="5" X="0" Y="120" W="520" H="{h}"/>{noteXml}
            <GuiElement Type="GUIGroup" AlignH="Center" Navigation="Vertical" Y="{GroupY}">
        {body}
              <GuiElement Type="CloseWindow" Text="Back" Template="CenteredMenuTextEntry" />
            </GuiElement>
            <GuiElement Type="CloseWindow" Text="" ActivateButton="ZW_CANCEL" ReceiveAllInput="True" Link="False"/>
          </Window>

        """.Replace("\r\n", "\n");
    }

    /// <summary>The page's note line as it currently reads, or null when there is no page.</summary>
    /// <remarks>
    /// It is the one TextBlock on the page that is not the title, and the overlay writes over it
    /// the same way it writes over a row.
    /// </remarks>
    public static string? NoteIn(string menuXml) => NoteIn(menuXml, Local);

    public static string? NoteIn(string menuXml, ServersPageKind kind)
    {
        var start = menuXml.IndexOf("<Window Name=\"" + kind.Window + "\"", StringComparison.Ordinal);
        if (start < 0) return null;
        var end = menuXml.IndexOf("</Window>", start, StringComparison.Ordinal);
        if (end < 0) return null;
        var page = menuXml[start..end];

        const string mark = "<GuiElement Type=\"TextBlock\"";
        for (int at = page.IndexOf(mark, StringComparison.Ordinal); at >= 0;
             at = page.IndexOf(mark, at + 1, StringComparison.Ordinal))
        {
            var t = page.IndexOf("Text=\"", at, StringComparison.Ordinal);
            if (t < 0) continue;
            t += 6;
            var q = page.IndexOf('"', t);
            if (q < 0) continue;
            var text = page[t..q];
            if (text == Esc(kind.Title)) continue;           // that one is the title
            return text;
        }
        return null;
    }

    /// <summary>The rows a page carries, read back out of the menu XML, in order.</summary>
    /// <remarks>
    /// ⚠ THE PAGE ITSELF IS THE RECORD. The overlay has to know what a row currently says before
    /// it can find it in memory and write over it, and asking the file means the two halves need
    /// no agreement beyond the page they both read.
    /// </remarks>
    public static List<string> RowsIn(string menuXml) => Rows(menuXml).ConvertAll(r => r.Text);

    public static List<string> RowsIn(string menuXml, ServersPageKind kind) =>
        Rows(menuXml, kind).ConvertAll(r => r.Text);

    /// <summary>
    /// The rows on the page: each one's scene name and the text it shows, in the order they appear.
    /// </summary>
    /// <remarks>
    /// ⚠ FOUND BY SHAPE, NOT BY A NAME THAT CAN BE GUESSED. A row used to be called
    /// <c>MP_Slot_00</c>, so the rows could be looked for one predicted name at a time. A row now
    /// carries its own session id, so there is nothing to predict and the page is read instead:
    /// every <c>LoadScene</c> entry whose scene is a row name, in document order.
    /// <para>
    /// ⚠ AND IT HAS TO FIND THEM. The keeper compares this count with the number of sessions
    /// running, so one that always answered "none" would have it rewrite the page and reload the
    /// frontend again and again.
    /// </para>
    /// </remarks>
    public static List<(string Scene, string Text)> Rows(string menuXml) => Rows(menuXml, Local);

    public static List<(string Scene, string Text)> Rows(string menuXml, ServersPageKind kind)
    {
        var outv = new List<(string, string)>();
        var start = menuXml.IndexOf("<Window Name=\"" + kind.Window + "\"", StringComparison.Ordinal);
        if (start < 0) return outv;
        var end = menuXml.IndexOf("</Window>", start, StringComparison.Ordinal);
        if (end < 0) return outv;

        var page = menuXml[start..end];
        int at = 0;
        while (outv.Count < MaxRows)
        {
            at = page.IndexOf("Scene=\"", at, StringComparison.Ordinal);
            if (at < 0) break;
            at += 7;
            var q = page.IndexOf('"', at);
            if (q < 0) break;
            var scene = page[at..q];
            at = q + 1;

            if (!scene.StartsWith(JoinPrefix, StringComparison.OrdinalIgnoreCase)
                && !scene.StartsWith(SlotPrefix, StringComparison.OrdinalIgnoreCase))
                continue;                               // Refresh, Back, anything else on the page

            var t = page.IndexOf("Text=\"", at, StringComparison.Ordinal);
            if (t < 0) break;
            t += 6;
            var e2 = page.IndexOf('"', t);
            if (e2 < 0) break;
            outv.Add((scene, page[t..e2]));
            at = e2 + 1;
        }
        return outv;
    }
}
