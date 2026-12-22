// The server's own window. Not "a server" -- a LIST of them, the way the Mod Studio panel kept one:
// every server you have made is a row that says whether it is on or off, and the buttons act on the
// row you picked.
//
// The author: "i want it too be like how it was in mod studio where you can make multiple servers that
// displays if they are on or off", after "i want too be able too turn the server off, delete it
// change level for it change port for it each".
//
// Several at once is real, not cosmetic: each row owns its own SessionServer, its own UDP port and
// its own registry entry, so two rows that are on are two servers the in-game browser lists
// separately. (The one shared thing is the LAN discovery port, which is bound with ReuseAddress
// precisely so every server on the machine answers the same broadcast.)
//
// The level list is built the same way the launcher and the studio build theirs -- the zip stems
// under <game>\Scenes\Locations\<code>\, with the shipped C## chapters left out, because a custom
// level's zip is named after the level while a chapter's is not:
//
//     Locations\S12\custom claude level.zip   -> "custom claude level"
//     Locations\C01\C01_NinjaVillage_Main.zip -> a chapter, skipped
//
// Shipped chapters can still be typed in by hand, since the box is editable.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Mp;

/// <summary>One server in the list: what it is set to, and the live one if it is on.</summary>
public sealed class ServerDef
{
    public string Name { get; set; } = "Mini Ninjas";
    /// <summary>What it is SET to. 0 means "any free port"; while it runs, see <see cref="LivePort"/>.</summary>
    public int Port { get; set; }
    public int Max { get; set; } = 4;        // up to Protocol.MaxPlayers
    public string Level { get; set; } = "";
    /// <summary>Snapshots per second this server sends: what decides how often a remote player's
    /// position changes at all, and therefore how much there is to smooth over.</summary>
    public int Tick { get; set; } = Protocol.TickHz;
    /// <summary>Console commands every player runs on joining, one per line (Server rules).</summary>
    public string Rules { get; set; } = "";
    public SessionServer? Live { get; set; }

    public bool On => Live?.Running == true;
    public int LivePort => On ? Live!.Port : Port;
}

public sealed class MainForm : Form
{
    private readonly ListView _list = new()
    {
        View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
    };
    private readonly TextBox _name = new();
    private readonly NumericUpDown _port = new() { Minimum = 0, Maximum = 65535 };
    // ⚠ 100 is Protocol.MaxPlayers. A relay sends every player to every player, so the
    // traffic grows with the SQUARE of this number -- sixteen is about where one machine stops
    // coping. The window lets her choose; it does not pretend the choice is free.
    private readonly NumericUpDown _max = new() { Minimum = 1, Maximum = 100, Value = 4 };
    private readonly NumericUpDown _tickHz = new() { Minimum = Protocol.MinTickHz, Maximum = Protocol.MaxTickHz, Value = 20 };
    private readonly Button _applyTick = new() { Text = "Change rate" };
    private readonly NumericUpDown _copies = new() { Minimum = 1, Maximum = 4, Value = 2 };
    private readonly Button _launch = new() { Text = "Launch copies" };
    private readonly Button _settings = new() { Text = "Settings" };
    private CopyLauncher.Setup? _setup;
    private string _launcherPath = "";       // the Mod Launcher folder, if it was set in Settings
    private string _pythonPath = "";         // a python.exe with frida, if one was named
    private readonly ComboBox _level = new() { DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _game = new();
    private readonly Button _new = new() { Text = "New server" };
    private readonly Button _start = new() { Text = "Start" };
    private readonly Button _stop = new() { Text = "Stop" };
    private readonly Button _delete = new() { Text = "Delete" };
    private readonly Button _applyLevel = new() { Text = "Change level" };
    private readonly Button _applyPort = new() { Text = "Change port" };
    private readonly Button _browse = new() { Text = "...", Width = 32 };
    private readonly Button _refresh = new() { Text = "Rescan levels" };
    private readonly Label _status = new() { Text = "no servers yet", AutoSize = true };
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 500 };

    /* THE SECOND VIEW. The author: "we can have a button too view between manually updating server
       settings and vieweing server player information each" -- so the lower half of the window is
       either the settings for the picked server or a look at what that server is doing, and the
       button swaps them. Everything here is about the PICKED row: one server's players, one
       server's packets, never a mix. */
    // ⚠ ASCII only. The label is what UI Automation reports as the button's NAME, and a
    // non-ASCII one came back mangled in the harness (PowerShell 5.1 reads a BOM-less UTF-8
    // script as ANSI), so the test could not find its own button.
    private readonly Button _mode = new() { Text = "Players && traffic >>" };
    private readonly Button _rules = new() { Text = "Server rules" };
    private readonly Panel _settingsHost = new() { Dock = DockStyle.Top, Height = 160 };
    private readonly Panel _watchHost = new() { Dock = DockStyle.Top, Height = 160, Visible = false };
    private readonly ListView _players = new()
    {
        View = View.Details, FullRowSelect = true, HideSelection = false, Dock = DockStyle.Fill,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
    };
    private readonly CheckBox _flood = new()
    {
        Text = "show the 20/s position + snapshot packets", AutoSize = true,
    };
    private readonly CheckBox _pause = new() { Text = "pause", AutoSize = true };
    private readonly Button _clearTap = new() { Text = "Clear", Width = 70 };
    private readonly Label _rate = new() { Text = "", AutoSize = true };
    private readonly TextBox _traffic = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
        Visible = false, Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };
    private bool _watching;
    private long _lastIn, _lastOut, _lastTick;
    private DateTime _lastRate = DateTime.Now;

    private readonly List<ServerDef> _defs = new();
    private readonly string _settingsPath;
    /// <summary>Set while the fields are filled from a row, so writing them back is skipped.</summary>
    private bool _loading;

    public MainForm()
    {
        Text = "Mini Ninjas session servers";
        Width = 820;
        Height = 680;
        MinimumSize = new Size(640, 520);
        StartPosition = FormStartPosition.CenterScreen;

        // ⚠ MNMP_SETTINGS exists so the test harness never touches the file a real window owns.
        // It did: test_gui.ps1 moved server-settings.json aside and restored it while the author's own
        // window was running, and her server came back on a level she had changed away from --
        // which then loaded under her feet, because the session is where the level comes from.
        // ⚠ Named so they can be told apart from the outside: there are now two lists and two
        // text boxes in this window, and test_gui.ps1 drives it through UI Automation, where
        // "the first Edit" stops meaning anything the moment a second one appears.
        _list.AccessibleName = "servers";
        _players.AccessibleName = "players";
        _log.AccessibleName = "log";
        _traffic.AccessibleName = "traffic";

        _settingsPath = Environment.GetEnvironmentVariable("MNMP_SETTINGS")
                        ?? Path.Combine(AppContext.BaseDirectory, "server-settings.json");
        BuildLayout();
        LoadSettings();
        RescanLevels();
        RebuildList();
        if (_defs.Count > 0) Select(0);
        LoadFields();

        _list.SelectedIndexChanged += (_, _) => { LoadFields(); SyncTap(); BaseRates(); };
        _new.Click += (_, _) => NewServer();
        _start.Click += (_, _) => StartSelected();
        _stop.Click += (_, _) => StopSelected();
        _delete.Click += (_, _) => DeleteSelected();
        _applyLevel.Click += (_, _) => ApplyLevel();
        _applyPort.Click += (_, _) => ApplyPort();
        _browse.Click += (_, _) => BrowseGame();
        _refresh.Click += (_, _) => RescanLevels();
        _mode.Click += (_, _) => ToggleMode();
        _rules.Click += (_, _) => EditRules();
        _applyTick.Click += (_, _) => ApplyTick();
        _launch.Click += async (_, _) => await LaunchCopies();
        _settings.Click += (_, _) => OpenSettings();
        _tickHz.ValueChanged += (_, _) => Edited(d => { if (!d.On) d.Tick = (int)_tickHz.Value; });
        _flood.CheckedChanged += (_, _) => SyncTap();
        _clearTap.Click += (_, _) => { _traffic.Clear(); };

        // the fields edit the row you picked
        _name.TextChanged += (_, _) => Edited(d => d.Name = _name.Text);
        _max.ValueChanged += (_, _) => Edited(d => d.Max = (int)_max.Value);
        _level.TextChanged += (_, _) => Edited(d => d.Level = _level.Text);
        _port.ValueChanged += (_, _) => Edited(d =>
        {
            if (!d.On) d.Port = (int)_port.Value;   // a running one moves with Change port, not here
        });

        _tick.Tick += (_, _) => RefreshList();
        _tick.Start();
        var stale = SweepStaleEntries();
        if (stale > 0) Say($"cleared {stale} dead server entr(y/ies) left over from earlier runs.");
        FormClosing += (_, _) => ShutDown();
    }

    // ---------------------------------------------------------------- layout

    private void BuildLayout()
    {
        var pad = new Padding(6);

        _list.Columns.Add("Server", 190);
        _list.Columns.Add("Port", 60, HorizontalAlignment.Right);
        _list.Columns.Add("Players", 60, HorizontalAlignment.Right);
        _list.Columns.Add("Level", 200);
        _list.Columns.Add("", 70);              // on / off
        _list.Dock = DockStyle.Fill;
        var listPanel = new Panel { Dock = DockStyle.Top, Height = 170, Padding = pad };
        listPanel.Controls.Add(_list);

        var buttons = new Panel { Dock = DockStyle.Top, Height = 40, Padding = pad };
        foreach (var b in new[] { _delete, _stop, _start, _new })   // Dock=Left reverses the order
        {
            b.Width = b == _new ? 110 : 80;
            b.Dock = DockStyle.Left;
            b.Margin = new Padding(0, 0, 6, 0);
            buttons.Controls.Add(b);
        }
        _mode.Width = 150;
        _mode.Dock = DockStyle.Right;
        buttons.Controls.Add(_mode);
        _rules.Width = 110;
        _rules.Dock = DockStyle.Right;
        buttons.Controls.Add(new Panel { Width = 6, Dock = DockStyle.Right });
        buttons.Controls.Add(_rules);

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 4, Height = 160, Padding = pad,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));

        void Row(string label, Control field, Control? extra = null, Control? right = null)
        {
            var r = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            grid.Controls.Add(new Label
            {
                Text = label, AutoSize = true, Margin = new Padding(0, 7, 0, 0),
            }, 0, r);
            field.Dock = DockStyle.Fill;
            grid.Controls.Add(field, 1, r);
            if (extra is not null) grid.Controls.Add(extra, 2, r);
            if (right is not null) { right.Dock = DockStyle.Fill; grid.Controls.Add(right, 3, r); }
        }

        Row("Server name", _name);
        Row("Port", _port, null, _applyPort);
        Row("Players", _max);
        Row("Updates/s", _tickHz, null, _applyTick);
        Row("Level", _level, null, _applyLevel);
        Row("Game folder", _game, _browse, _refresh);
        /* ⚠ AS TALL AS ITS ROWS. This panel was a fixed 160px of 30px rows: five fitted and
           anything past that was drawn beyond the edge and invisible. It has eaten two rows that
           way -- Level (when a copies row was added) and Game folder (when Updates/s was), and the
           second one was silently why the level list looked wrong, since the game folder it was
           scanning could not be seen or corrected. Sized from the row count, it cannot happen
           again. */
        _settingsHost.Height = grid.RowCount * 30 + 16;
        grid.Dock = DockStyle.Fill;
        _settingsHost.Controls.Add(grid);

        // the other half of the same space: who is in THIS server and what it is saying
        _players.Columns.Add("#", 32, HorizontalAlignment.Right);
        _players.Columns.Add("Player", 110);
        _players.Columns.Add("Address", 140);
        _players.Columns.Add("Position", 150);
        _players.Columns.Add("Facing", 60, HorizontalAlignment.Right);
        _players.Columns.Add("Speed", 55, HorizontalAlignment.Right);
        _players.Columns.Add("Seen", 50, HorizontalAlignment.Right);
        _players.Columns.Add("Fields", 50, HorizontalAlignment.Right);
        var watchBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 28, Padding = new Padding(2, 4, 2, 0),
        };
        watchBar.Controls.Add(_flood);
        watchBar.Controls.Add(_pause);
        watchBar.Controls.Add(_clearTap);
        watchBar.Controls.Add(_rate);
        _watchHost.Padding = pad;
        _watchHost.Controls.Add(_players);
        _watchHost.Controls.Add(watchBar);

        var statusBar = new Panel
        {
            Dock = DockStyle.Top, Height = 24, Padding = new Padding(8, 2, 8, 2),
        };
        _status.Dock = DockStyle.Left;
        statusBar.Controls.Add(_status);

        _log.Dock = DockStyle.Fill;
        var logPanel = new Panel { Dock = DockStyle.Fill, Padding = pad };
        logPanel.Controls.Add(_log);

        _traffic.Dock = DockStyle.Fill;
        logPanel.Controls.Add(_traffic);

        /* ITS OWN STRIP, bottom right. Launching copies is not a setting of the server, it is
           something done with one, and the settings grid is a fixed height that silently clips the
           rows past its edge -- which is how a sixth row there hid the Level row. Dock=Right
           stacks right to left in the order added, so the button sits furthest right. */
        var copiesBar = new Panel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(8, 4, 8, 4) };
        _launch.Width = 110;
        _launch.Dock = DockStyle.Right;
        _copies.Width = 48;
        _copies.Dock = DockStyle.Right;
        _copies.Margin = new Padding(0, 0, 6, 0);
        var copiesLab = new Label
        {
            Text = "Game copies", AutoSize = true, Dock = DockStyle.Right,
            Padding = new Padding(0, 5, 6, 0),
        };
        // ⚠ Dock=Right is applied from the LAST control added to the first, so the one added
        // last ends up furthest right. Added this way round it reads "Game copies [2] [Launch]";
        // the other way round put the label on the far right, which is backwards.
        _settings.Width = 90;
        _settings.Dock = DockStyle.Left;      // the other end of the strip from the launching
        copiesBar.Controls.Add(_settings);
        copiesBar.Controls.Add(copiesLab);
        copiesBar.Controls.Add(_copies);
        copiesBar.Controls.Add(_launch);

        Controls.Add(logPanel);
        Controls.Add(copiesBar);
        Controls.Add(statusBar);
        Controls.Add(_watchHost);
        Controls.Add(_settingsHost);
        Controls.Add(buttons);
        Controls.Add(listPanel);
    }

    // ---------------------------------------------------------------- the list

    private ServerDef? Sel =>
        _list.SelectedIndices.Count > 0 && _list.SelectedIndices[0] < _defs.Count
            ? _defs[_list.SelectedIndices[0]] : null;

    private void Select(int i)
    {
        if (i < 0 || i >= _list.Items.Count) return;
        _list.Items[i].Selected = true;
        _list.Items[i].Focused = true;
    }

    private void RebuildList()
    {
        var keep = _list.SelectedIndices.Count > 0 ? _list.SelectedIndices[0] : -1;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var _ in _defs)
        {
            _list.Items.Add(new ListViewItem(new[] { "", "", "", "", "" })
            {
                UseItemStyleForSubItems = false,    // so on/off can be coloured on its own
            });
        }
        _list.EndUpdate();
        RefreshList();
        if (keep >= 0) Select(Math.Min(keep, _list.Items.Count - 1));
    }

    /// <summary>The row text, twice a second: this is where "on or off" actually shows.</summary>
    private void RefreshList()
    {
        if (_list.Items.Count != _defs.Count) { RebuildList(); return; }
        for (var i = 0; i < _defs.Count; i++)
        {
            var d = _defs[i];
            var it = _list.Items[i];
            var players = d.On ? d.Live!.Snapshot().players : 0;
            var level = d.On ? d.Live!.Session.Level : d.Level;
            var port = d.LivePort == 0 ? "any" : d.LivePort.ToString();
            string[] cells =
            {
                d.Name, port, d.On ? players + "/" + d.Max : "-/" + d.Max, level,
                d.On ? "on" : "off",
            };
            for (var c = 0; c < cells.Length; c++)
                if (it.SubItems[c].Text != cells[c]) it.SubItems[c].Text = cells[c];
            var colour = d.On ? Color.FromArgb(0, 120, 40) : Color.Gray;
            if (it.SubItems[4].ForeColor != colour) it.SubItems[4].ForeColor = colour;
        }

        var on = _defs.Count(d => d.On);
        var detail = "";
        if (Sel is { } s)
            detail = "   |   '" + s.Name + "': " + (s.On
                ? $"on, port {s.LivePort}, level '{s.Live!.Session.Level}', " +
                  $"{s.Live.Snapshot().players}/{s.Max} player(s), id {s.Live.Session.Id}"
                : "off");
        _status.Text = _defs.Count == 0
            ? "no servers yet -- press New server"
            : $"{_defs.Count} server(s), {on} on" + detail;

        if (_watching) RefreshWatch();
        _start.Enabled = Sel is { On: false };
        _stop.Enabled = Sel is { On: true };
        _delete.Enabled = Sel is not null;
        _applyLevel.Enabled = Sel is not null;
        _applyPort.Enabled = Sel is not null;
        _applyTick.Enabled = Sel is not null;
        // ⚠ ALWAYS LIVE. Launching copies has nothing to do with the server list: it opens
        // game windows. If a running server happens to be picked they join it, and if not they
        // come up with the in-game browser. It was gated on a running server and spent a while
        // being a grey button that explained nothing.
        _launch.Enabled = true;
        _name.Enabled = _max.Enabled = Sel is { On: false };    // a live server keeps its name
    }

    /// <summary>Swap the lower half: edit this server, or watch it.</summary>
    private void ToggleMode()
    {
        _watching = !_watching;
        _settingsHost.Visible = !_watching;
        _watchHost.Visible = _watching;
        _log.Visible = !_watching;
        _traffic.Visible = _watching;
        _mode.Text = _watching ? "<< Server settings" : "Players && traffic >>";
        if (_watching)
        {
            _traffic.Clear();
            BaseRates();
        }
        SyncTap();
        RefreshList();
    }

    /// <summary>Exactly one server is ever tapped: the one being looked at, while it is being
    /// looked at. Everywhere else the tap costs one bool test per packet, which is the point --
    /// this can be left in without a session paying for it.</summary>
    /// <summary>Start counting from where the server IS.
    ///
    /// These used to be zeroed when the view opened, while the server's own counters keep running
    /// from when it started -- so the first reading showed every packet the session had ever sent
    /// divided by one second. On a session doing twenty a second that reads as thousands, which is
    /// what "it does not look like tickrate is 20" was looking at.</summary>
    private void BaseRates()
    {
        var live = Sel?.Live;
        _lastIn = live?.PacketsIn ?? 0;
        _lastOut = live?.PacketsOut ?? 0;
        _lastTick = live is null ? 0 : live.Snapshot().tick;
        _lastRate = DateTime.Now;
    }

    private void SyncTap()
    {
        foreach (var d in _defs)
        {
            if (d.Live is null) continue;
            var on = _watching && ReferenceEquals(d, Sel);
            d.Live.Tapping = on;
            d.Live.TapFlood = on && _flood.Checked;
            if (!on) d.Live.DrainTap();         // do not keep stale lines for the next look
        }
    }

    /// <summary>The watch view, on the same half-second tick as the list.</summary>
    private void RefreshWatch()
    {
        var d = Sel;
        if (d?.Live is null || !d.On)
        {
            if (_players.Items.Count > 0) _players.Items.Clear();
            _rate.Text = d is null ? "   pick a server" : "   '" + d.Name + "' is off";
            return;
        }
        var live = d.Live;

        // who is in it
        var rows = live.PlayerRows();
        while (_players.Items.Count > rows.Count) _players.Items.RemoveAt(_players.Items.Count - 1);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i >= _players.Items.Count) _players.Items.Add(new ListViewItem(rows[i]));
            else
            {
                var it = _players.Items[i];
                for (var c = 0; c < rows[i].Length && c < it.SubItems.Count; c++)
                    if (it.SubItems[c].Text != rows[i][c]) it.SubItems[c].Text = rows[i][c];
            }
        }

        // what it is saying. ⚠ Drained even while paused, or the queue fills with lines nobody
        // will ever read and the DROPPED count becomes a lie about the server rather than the view.
        var lines = live.DrainTap();
        if (!_pause.Checked && lines.Count > 0)
        {
            // one AppendText, not one per line: a 20Hz flood with four players is 80 lines a tick
            var text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            if (_traffic.Lines.Length > 1200) _traffic.Clear();   // keep the box bounded
            _traffic.AppendText(text);
        }

        var now = DateTime.Now;
        var secs = (now - _lastRate).TotalSeconds;
        if (secs >= 1.0)
        {
            var din = live.PacketsIn - _lastIn;
            var dout = live.PacketsOut - _lastOut;
            var nowTick = live.Snapshot().tick;
            var ticks = nowTick - _lastTick;
            _lastIn = live.PacketsIn;
            _lastOut = live.PacketsOut;
            _lastTick = nowTick;
            _lastRate = now;
            // The MEASURED rate beside the one it was set to. "Is it actually 20?" is a question
            // the window should answer, not one to work out from packet counts.
            _rate.Text = string.Format("   {0:0.0} updates/s (set to {1})   {2}/s in, {3}/s out   " +
                                       "({4} in, {5} out, {6:0.0} KB in, {7:0.0} KB out{8})",
                                       ticks / secs, live.Session.TickHz,
                                       (int)(din / secs), (int)(dout / secs),
                                       live.PacketsIn, live.PacketsOut,
                                       live.BytesIn / 1024.0, live.BytesOut / 1024.0,
                                       live.TapDropped > 0
                                           ? ", " + live.TapDropped + " line(s) dropped" : "");
        }
    }

    private void LoadFields()
    {
        var d = Sel;
        if (d is null) return;
        _loading = true;
        try
        {
            _name.Text = d.Name;
            _port.Value = Math.Clamp(d.LivePort, 0, 65535);
            _max.Value = Math.Clamp(d.Max, 1, Protocol.MaxPlayers);
            _tickHz.Value = Math.Clamp(d.On ? d.Live!.Session.TickHz : d.Tick, Protocol.MinTickHz, Protocol.MaxTickHz);
            // ⚠ A RUNNING server shows the level it is actually on, and the row is updated to
            // match. The ComboBox raises TextChanged after this method returns (the guard flag is
            // already cleared by then), so the live value gets written back into the row whether
            // this line intends it or not -- better to say so than to leave it as a surprise.
            _level.Text = d.On ? d.Live!.Session.Level : d.Level;
            if (d.On) d.Level = d.Live!.Session.Level;
        }
        finally { _loading = false; }
        RefreshList();
    }

    private void Edited(Action<ServerDef> change)
    {
        if (_loading || Sel is not { } d) return;
        change(d);
        RefreshList();
        SaveSettings();
    }

    // ---------------------------------------------------------------- levels

    /// <summary>The same scan the launcher and the studio use: custom level zips, chapters out.</summary>
    private static List<string> CustomLevels(string gameDir)
    {
        var found = new List<string>();
        try
        {
            var loc = Path.Combine(gameDir, "Scenes", "Locations");
            if (!Directory.Exists(loc)) return found;
            foreach (var dir in Directory.GetDirectories(loc).OrderBy(d => d))
            {
                var code = Path.GetFileName(dir);
                // a shipped chapter is C01..C22 and its zip is NOT named after the level
                if (code.Length == 3 && (code[0] == 'C' || code[0] == 'c')
                    && char.IsDigit(code[1]) && char.IsDigit(code[2])) continue;
                foreach (var zip in Directory.GetFiles(dir, "*.zip").OrderBy(f => f))
                    found.Add(Path.GetFileNameWithoutExtension(zip));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>Where the game is, if it can be worked out: the usual place is a sibling folder.</summary>
    private static string GuessGameDir()
    {
        // ⚠ THE SAME WAY THE LAUNCHER DOES IT: Steam's registry keys, then the libraries named in
        // libraryfolders.vdf, then the path it expects inside each one. The author: "just do it the same
        // way mod launcher auto finds game".
        try
        {
            var viaSteam = SteamFinder.FindGame();
            if (viaSteam.Length > 0) return viaSteam;
        }
        catch (Exception) { }
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var sib = d.Parent is null ? null : Path.Combine(d.Parent.FullName, "Mini Ninjas");
            if (sib is not null && File.Exists(Path.Combine(sib, "ninja.exe"))) return sib;
            if (File.Exists(Path.Combine(d.FullName, "ninja.exe"))) return d.FullName;
        }
        return @"F:\SteamLibrary\steamapps\common\Mini Ninjas";
    }

    /// <summary>Every scene the game ships, chapter order -- the names the overlay's `load` and a
    /// session join resolve (the scene table at 0x8332c4).</summary>
    private static readonly string[] VanillaLevels =
    {
        "c01_ninjavillage", "c02_leavinghome", "c03_earthcastle", "c03_bosschamber",
        "c04_greatrivercanyon", "c06_bridgelake", "c06_hauntedforrest", "c07_night_castle",
        "c07_bosschamber", "c08_grassyhills", "c09_floodedvalley", "c09_watercastle",
        "c09_bossfight", "c10_winterrange", "c11_snowcastle", "c11_snowcastle_bosschamber",
        "c12_snowcanyon", "c13_volcanos_shadow", "c13_the_big_jump", "c14_final_approach",
        "c15_firecastle", "c15_firecastle_bosschamber",
    };

    private List<string> AllLevels()
    {
        var levels = new List<string>();
        foreach (var o in _level.Items) levels.Add(o.ToString() ?? "");
        return levels;
    }

    private void RescanLevels()
    {
        if (string.IsNullOrWhiteSpace(_game.Text)) _game.Text = GuessGameDir();
        var keep = _level.Text;
        var levels = CustomLevels(_game.Text);
        int custom = levels.Count;
        // ⚠ THE GAME'S OWN LEVELS TOO, by the names the in-game console and the join both take
        // (Commands.Levels in the overlay: a joining copy loads these as shipped scenes)
        foreach (var v in VanillaLevels) if (!levels.Contains(v, StringComparer.OrdinalIgnoreCase)) levels.Add(v);
        _loading = true;
        try
        {
            _level.Items.Clear();
            foreach (var l in levels) _level.Items.Add(l);
            _level.Text = !string.IsNullOrWhiteSpace(keep) ? keep
                        : levels.Count > 0 ? levels[0] : "";
        }
        finally { _loading = false; }
        Say((custom == 0
            ? $"no custom levels under {_game.Text}\\Scenes\\Locations -- check the game folder; "
            : $"{custom} custom level(s): {string.Join(", ", levels.Take(custom))}; ")
            + $"plus the game's {VanillaLevels.Length} own levels");
    }

    private void BrowseGame()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "The Mini Ninjas folder (the one with ninja.exe)",
            SelectedPath = Directory.Exists(_game.Text) ? _game.Text : "",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _game.Text = dlg.SelectedPath;
            RescanLevels();
            SaveSettings();
        }
    }

    // ---------------------------------------------------------------- the buttons

    private void NewServer()
    {
        var levels = AllLevels();
        var d = new ServerDef
        {
            Name = UniqueName(),
            Port = 0,                           // any free one, so two servers never collide
            Max = 4,
            Level = levels.Count > 0 ? levels[0] : "",
        };
        _defs.Add(d);
        RebuildList();
        Select(_defs.Count - 1);
        LoadFields();
        SaveSettings();
        Say($"made '{d.Name}'. It is off until you press Start.");
    }

    private string UniqueName()
    {
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? "Mini Ninjas" : "Mini Ninjas " + n;
            if (!_defs.Any(d => d.Name == name)) return name;
        }
    }

    private void StartSelected()
    {
        if (Sel is not { } d) { Say("pick a server first"); return; }
        if (d.On) { Say($"'{d.Name}' is already on (port {d.LivePort})."); return; }
        if (!StartDef(d)) return;
        LoadFields();                           // the port box shows the port it actually got
        SaveSettings();
    }

    private bool StartDef(ServerDef d)
    {
        // every level the box knows, with this server's own one first: the `info`/`joined` reply
        // carries the list, which is what the in-game browser offers
        var levels = AllLevels();
        var chosen = (d.Level ?? "").Trim();
        if (chosen.Length > 0)
        {
            levels.Remove(chosen);
            levels.Insert(0, chosen);
        }
        var live = new SessionServer(new Session(d.Name, d.Max, "", levels)
        {
            TickHz = Math.Clamp(d.Tick, Protocol.MinTickHz, Protocol.MaxTickHz),
            Rules = d.Rules,
        });
        var label = d.Name;
        live.Log += line =>
        {
            try { BeginInvoke(() => Say("[" + label + "] " + line)); }
            catch (Exception) { }               // the window went away mid-line; nothing to report
        };
        try
        {
            live.Start(d.Port);
        }
        catch (Exception e)
        {
            // the usual one: two servers on the SAME fixed port. Says which, instead of "an error".
            Say($"'{d.Name}' could not start on port {d.Port}: {e.Message}" +
                (d.Port != 0 ? "   (port 0 lets it pick a free one)" : ""));
            return false;
        }
        d.Live = live;
        SyncTap();                              // if this is the row being watched, tap it now
        RefreshList();
        return true;
    }

    private void StopSelected()
    {
        if (Sel is not { } d) { Say("pick a server first"); return; }
        if (!d.On) { Say($"'{d.Name}' is already off."); return; }
        d.Live!.Stop();
        d.Live = null;
        Say($"'{d.Name}' is off.");
        LoadFields();
    }

    /// <summary>How many snapshots a second this session sends -- the thing that decides how
    /// often the other player's position moves at all. Everyone in the session is told, so they
    /// match their own send rate to it without reconnecting.</summary>
    private void ApplyTick()
    {
        if (Sel is not { } d) { Say("pick a server first"); return; }
        var hz = (int)_tickHz.Value;
        d.Tick = hz;
        SaveSettings();
        if (!d.On) { Say($"'{d.Name}' will run at {hz} updates/s."); RefreshList(); return; }
        d.Live!.SetTick(hz);
        BaseRates();
    }

    /// <summary>The picked server's rules: console commands every player runs when they join.
    /// A running server sends a changed text to everyone already in it.</summary>
    private void EditRules()
    {
        if (Sel is not { } d) { Say("pick a server first"); return; }
        try
        {
            using var dlg = new RulesForm(d.Name, d.Rules, d.On);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            if (dlg.Rules == d.Rules) return;
            d.Rules = dlg.Rules;
            SaveSettings();
            var n = d.Rules.Split('\n').Count(l => l.Trim() is { Length: > 0 } t
                                                   && !t.StartsWith('#') && !t.StartsWith("//"));
            if (d.On) d.Live!.SetRules(d.Rules);
            else Say($"'{d.Name}' rules saved: {n} command(s), run by each player on joining.");
        }
        catch (Exception e) { Say("Server rules could not open: " + e.Message); }
    }

    /// <summary>Where the launcher and Python are, for starting copies. Both may be empty,
    /// which is the search that was happening anyway.</summary>
    private void OpenSettings()
    {
        try
        {
            using var dlg = new SettingsForm(_launcherPath, _game.Text);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            if (dlg.LauncherPath == _launcherPath) return;
            _launcherPath = dlg.LauncherPath;
            SaveSettings();
            _setup = null;                    // or the next launch reuses the old paths
            Say(_launcherPath.Length > 0
                ? "launcher: " + _launcherPath
                : "launcher: it will be looked for automatically");
        }
        catch (Exception e)
        {
            // ⚠ SAY IT. This handler threw and the window showed nothing at all, which cost an
            // hour of poking at window handles to work out that the dialog was never opening.
            Say("Settings could not open: " + e.Message);
        }
    }

    /// <summary>Start game copies that join the picked server, so a session can be play-tested
    /// from here. One injector per copy, all C# -- see CopyLauncher.</summary>
    private async Task LaunchCopies()
    {
        // a running server that is picked is joined; otherwise the copies just open
        var port = Sel is { On: true } picked ? picked.LivePort : 0;
        var want = (int)_copies.Value;
        var game = _game.Text;
        _launch.Enabled = false;
        try
        {
            if (_setup is null || !_setup.Ready)
            {
                Say("looking for the launcher's injector and overlay...");
                // ⚠ off the UI thread anyway: it walks a few folders and a window that stops
                // repainting while it does looks broken.
                var g = game;
                var lp = _launcherPath;
                _setup = await Task.Run(() => CopyLauncher.Find(g, lp));
                Say(CopyLauncher.Describe(_setup));
            }
            if (!_setup.Ready) return;
            CopyLauncher.Launch(_setup, port, want, "mia", game, Say);
        }
        catch (Exception e)
        {
            Say("the copies did not start: " + e.Message);
        }
        finally
        {
            _launch.Enabled = Sel is { On: true };
        }
    }

    private void ApplyLevel()
    {
        if (Sel is not { } d) { Say("pick a server first"); return; }
        var lvl = _level.Text.Trim();
        if (lvl.Length == 0) { Say("type or pick a level first"); return; }
        d.Level = lvl;
        SaveSettings();
        if (!d.On) { Say($"'{d.Name}' will start on '{lvl}'."); RefreshList(); return; }
        d.Live!.SetLevel(lvl);                  // tells everyone in the session, too
    }

    /// <summary>Move it to another port. A port is not something a live socket can be talked into,
    /// so a running server is rebound: same name, same slots, same level, new address -- which is
    /// why anyone who was connected has to join again. Said out loud rather than discovered.</summary>
    private void ApplyPort()
    {
        if (Sel is not { } d) { Say("pick a server first"); return; }
        var want = (int)_port.Value;
        if (!d.On)
        {
            d.Port = want;
            Say($"'{d.Name}' will start on {(want == 0 ? "any free port" : want.ToString())}.");
            RefreshList();
            SaveSettings();
            return;
        }
        if (want == d.LivePort) { Say($"'{d.Name}' is already on port {want}."); return; }
        var players = d.Live!.Snapshot().players;
        var level = d.Live.Session.Level;
        Say($"'{d.Name}': moving from port {d.LivePort} to " +
            $"{(want == 0 ? "a free port" : want.ToString())}...");
        d.Live.Stop();
        d.Live = null;
        d.Port = want;
        d.Level = level;
        if (!StartDef(d)) { LoadFields(); return; }
        if (players > 0)
            Say($"⚠ {players} player(s) were connected to the old port and will have to join " +
                "again -- the game sends to the address it joined on.");
        LoadFields();
        SaveSettings();
    }

    /// <summary>Delete the server: off, off the browser's list, and out of the list here. It also
    /// clears the leftovers -- entries a crashed copy left behind, which the browser would keep
    /// showing for twelve seconds and which otherwise pile up by the dozen.</summary>
    private void DeleteSelected()
    {
        if (Sel is not { } d) { Say("pick a server first"); return; }
        if (d.On) { d.Live!.Stop(); d.Live = null; }
        _defs.Remove(d);
        Say($"deleted '{d.Name}'.");
        RebuildList();
        if (_defs.Count > 0) Select(0);
        LoadFields();
        SaveSettings();
        var stale = SweepStaleEntries();
        if (stale > 0) Say($"also cleared {stale} leftover entr(y/ies) from a copy that crashed.");
    }

    /// <summary>Registry entries that stopped beating. The browser already ignores an entry older
    /// than twelve seconds, so removing one changes nothing a player can see -- it only stops the
    /// folder filling up with servers that no longer exist.</summary>
    private int SweepStaleEntries()
    {
        var dir = _defs.FirstOrDefault(d => d.On)?.Live?.RegistryDir ?? new LocalRegistry().Dir;
        var gone = 0;
        try
        {
            foreach (var f in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var o = JsonNode.Parse(File.ReadAllText(f)) as JsonObject;
                    var beat = o?["beat"] is { } b && double.TryParse(b.ToString(), out var bv)
                        ? bv : 0;
                    if (Session.Now - beat <= 12.0) continue;       // still alive; leave it alone
                    File.Delete(f);
                    gone++;
                }
                catch (Exception) { }           // a half-written entry is not worth a message
            }
        }
        catch (Exception) { }
        return gone;
    }

    private void ShutDown()
    {
        SaveSettings();
        foreach (var d in _defs.Where(d => d.On))
        {
            d.Live!.Stop();                     // or every running one stays on the browser's list
            d.Live = null;
        }
    }

    private void Say(string line)
    {
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    }

    // ---------------------------------------------------------------- settings

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) { _game.Text = GuessGameDir(); return; }
            if (JsonNode.Parse(File.ReadAllText(_settingsPath)) is not JsonObject o) return;
            if (o["game"] is { } g) _game.Text = g.ToString();
            if (o["launcher"] is { } lp) _launcherPath = lp.ToString();
            if (o["python"] is { } pp) _pythonPath = pp.ToString();

            if (o["servers"] is JsonArray arr)
            {
                foreach (var row in arr.OfType<JsonObject>()) _defs.Add(DefFrom(row));
            }
            else if (o["name"] is not null)
            {
                // the one-server file this window used to write: keep what was in it rather than
                // starting someone's list empty
                _defs.Add(DefFrom(o));
            }
        }
        catch (Exception) { _game.Text = GuessGameDir(); }
        if (string.IsNullOrWhiteSpace(_game.Text)) _game.Text = GuessGameDir();
    }

    private static ServerDef DefFrom(JsonObject o)
    {
        var d = new ServerDef();
        if (o["name"] is { } n && n.ToString().Length > 0) d.Name = n.ToString();
        if (o["port"] is { } p && int.TryParse(p.ToString(), out var pv))
            d.Port = Math.Clamp(pv, 0, 65535);
        if (o["max"] is { } m && int.TryParse(m.ToString(), out var mv))
            d.Max = Math.Clamp(mv, 1, Protocol.MaxPlayers);
        if (o["tick"] is { } t && int.TryParse(t.ToString(), out var tv))
            d.Tick = Math.Clamp(tv, Protocol.MinTickHz, Protocol.MaxTickHz);
        if (o["level"] is { } l) d.Level = l.ToString();
        if (o["rules"] is { } ru) d.Rules = ru.ToString();
        // ⚠ not read back: heavy is off for every server until the server-side brain decides otherwise
        return d;
    }

    private void SaveSettings()
    {
        try
        {
            var arr = new JsonArray();
            foreach (var d in _defs)
                arr.Add((JsonNode)new JsonObject
                {
                    ["name"] = d.Name, ["port"] = d.Port, ["max"] = d.Max, ["level"] = d.Level,
                    ["tick"] = d.Tick, ["rules"] = d.Rules,
                });
            var o = new JsonObject
            {
                ["game"] = _game.Text, ["launcher"] = _launcherPath, ["python"] = _pythonPath,
                ["servers"] = arr,
            };
            File.WriteAllText(_settingsPath,
                o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
