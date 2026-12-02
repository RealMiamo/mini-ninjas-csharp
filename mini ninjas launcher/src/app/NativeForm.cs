using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Launcher;

/// <summary>
/// The launcher without a display engine: a window Windows draws itself.
/// </summary>
/// <remarks>
/// ⚠ WHY THIS EXISTS. The HTML interface needs Edge WebView2, and that is the one part of the
/// launcher that can fail on somebody else's machine for reasons they cannot do anything about —
/// a playtester got "the launcher could not start its interface" twice, and bundling the engine
/// took the download from 49 MB to 370 MB without fixing it for them. Nothing here can fail that
/// way: it is WinForms, which is in the runtime the launcher already carries.
/// <para>
/// ⚠ IT IS STAGE ONE, AND IT IS HONEST ABOUT THAT. What a person needs to play mods is here —
/// the game folder, the list of mods, what is switched on, and Play. The parts that are not
/// (GameBanana browsing, shading presets, the fix installers, achievements, updates) are named on
/// the window rather than quietly missing, and each one moves over in turn. The backend is
/// untouched: every button below calls the same <see cref="Api"/> method the HTML interface calls.
/// </para>
/// <para>
/// ⚠ THE MOD LIST IS READ AS JSON ON PURPOSE. <c>Api.list_mods()</c> hands back anonymous objects
/// shaped for the page, and the page is the contract — fourteen fields that the HTML reads by
/// name. Turning them into a C# type to read them here would mean changing that shape, and the
/// first thing a native window must not do is break the one that works. So it serialises what the
/// page would have been given and reads the same field names out of it.
/// </para>
/// </remarks>
public sealed partial class NativeForm : Form, ILauncherHost
{
    readonly Api _api;
    readonly ListView _mods = new();
    readonly TextBox _game = new();
    readonly Button _play = new(), _browse = new(), _detect = new(), _folder = new(), _full = new();
    readonly Label _status = new(), _note = new();
    readonly CheckBox _popups = new(), _levels = new();

    JsonObject _cfg = new();
    readonly List<JsonObject> _rows = [];
    readonly string? _engineProblem;

    static readonly Color Back = Color.FromArgb(0x14, 0x16, 0x1a);
    static readonly Color Panel = Color.FromArgb(0x1b, 0x1f, 0x26);
    static readonly Color Ink = Color.FromArgb(0xe6, 0xe9, 0xef);
    static readonly Color Dim = Color.FromArgb(0x9a, 0xa4, 0xb2);
    static readonly Color Accent = Color.FromArgb(0x2f, 0x81, 0xf7);

    /// <param name="engineProblem">
    /// Why the HTML interface is not being shown, when that is why we are here. Shown to the
    /// person, because "it looks different today" deserves an answer on the window itself.
    /// </param>
    public NativeForm(Api api, string? engineProblem = null)
    {
        _api = api;
        _engineProblem = engineProblem;
        _api.Host = this;

        Text = "Mini Ninjas Magic Mod Launcher v" + Api.CurrentVersion;
        ClientSize = new Size(900, 560);
        MinimumSize = new Size(760, 480);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Back;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 9f);
        LoadIcon();
        Build();

        HandleCreated += (_, _) => Chrome.MakeDark(Handle);
        Shown += (_, _) => { Chrome.MakeDark(Handle); Load(); _api.StartAchievementWatch(); };
        FormClosed += (_, _) => _api.StopAchievementWatch();
    }

    void LoadIcon()
    {
        try
        {
            var p = Path.Combine(Api.AppDir, "logo", "logo.ico");
            if (File.Exists(p)) { Icon = new Icon(p); return; }
        }
        catch { }
        try
        {
            if (Environment.ProcessPath is { } exe) Icon = Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
    }

    // ── the window ──────────────────────────────────────────────────────────────────────────
    void Build()
    {
        var pad = 12;

        var head = new Label
        {
            Text = "Mini Ninjas Magic Mod Launcher",
            Font = new Font("Segoe UI Semibold", 13f),
            ForeColor = Ink, AutoSize = true, Location = new Point(pad, pad),
        };
        Controls.Add(head);

        _note.Text = _engineProblem is null
            ? "Mods, fixes and Play — no display engine needed."
            : "The old interface could not start on this machine, so here is the one that needs nothing.";
        _note.ForeColor = Dim;
        _note.AutoSize = true;
        _note.Location = new Point(pad, pad + 26);
        Controls.Add(_note);

        // ── the game folder ────────────────────────────────────────────────────────────────
        var gl = new Label
        {
            Text = "Game folder", ForeColor = Dim, AutoSize = true,
            Location = new Point(pad, pad + 56),
        };
        Controls.Add(gl);

        _game.Location = new Point(pad, pad + 76);
        _game.Width = 520;
        _game.BackColor = Panel;
        _game.ForeColor = Ink;
        _game.BorderStyle = BorderStyle.FixedSingle;
        _game.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _game.TextChanged += (_, _) => { _cfg["game_path"] = _game.Text; Dirty(); };
        Controls.Add(_game);

        Style(_browse, "Browse…", new Point(pad + 532, pad + 75));
        _browse.Click += (_, _) =>
        {
            var p = PickFolder("Where Mini Ninjas is installed");
            if (p is not null) _game.Text = p;
        };
        Controls.Add(_browse);

        Style(_detect, "Find it", new Point(pad + 628, pad + 75));
        _detect.Click += (_, _) =>
        {
            var found = _api.auto_detect()?.ToString();
            if (!string.IsNullOrWhiteSpace(found)) { _game.Text = found!; Status("Found it."); }
            else Status("No Mini Ninjas install found — point Browse at it.");
        };
        Controls.Add(_detect);

        // ── the tabs ───────────────────────────────────────────────────────────────────────
        _strip.Location = new Point(pad, pad + 104);
        _strip.Size = new Size(864, 30);
        _strip.BackColor = Back;
        _strip.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _strip.WrapContents = false;
        Controls.Add(_strip);

        _body.Location = new Point(pad, pad + 134);
        _body.Size = new Size(864, 300);
        _body.BackColor = Back;
        _body.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(_body);

        var modsPage = AddPage("Mods");
        var fixesPage = AddPage("Fixes");
        var shadingPage = AddPage("Shading");
        var achvPage = AddPage("Achievements");
        var aboutPage = AddPage("About");

        _mods.Dock = DockStyle.Fill;
        _mods.View = View.Details;
        _mods.CheckBoxes = true;
        _mods.FullRowSelect = true;
        _mods.BackColor = Panel;
        _mods.ForeColor = Ink;
        _mods.BorderStyle = BorderStyle.FixedSingle;
        _mods.Columns.Add("Mod", 300);
        _mods.Columns.Add("Author", 130);
        _mods.Columns.Add("Version", 80);
        _mods.Columns.Add("What it does", 330);
        // ⚠ AND THE HEADER ROW. A ListView ignores BackColor for its column headers — they come
        // out white above a black list. OwnerDraw lets the header be painted; the rows themselves
        // are handed straight back to Windows (DrawDefault), which already honours the colours.
        _mods.OwnerDraw = true;
        _mods.DrawColumnHeader += (_, e) =>
        {
            using var b = new SolidBrush(Panel);
            e.Graphics.FillRectangle(b, e.Bounds);
            using var pen = new Pen(Color.FromArgb(0x2c, 0x33, 0x3d));
            e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", Font,
                new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height),
                Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        };
        // ⚠ AND THE LAST COLUMN MUST REACH THE EDGE. Whatever is left over to the right of the
        // final column is header that DrawColumnHeader is never asked to paint, so it stays white
        // — a small bright square in the corner of a dark window. Giving the last column the rest
        // of the width leaves nothing over.
        void FillLastColumn()
        {
            if (_mods.Columns.Count == 0) return;
            int used = 0;
            for (int i = 0; i < _mods.Columns.Count - 1; i++) used += _mods.Columns[i].Width;
            int room = _mods.ClientSize.Width - used - 2;
            if (room > 60) _mods.Columns[^1].Width = room;
        }
        _mods.Resize += (_, _) => FillLastColumn();
        _mods.HandleCreated += (_, _) => FillLastColumn();
        _mods.DrawItem += (_, e) => e.DrawDefault = true;
        _mods.DrawSubItem += (_, e) => e.DrawDefault = true;
        // ⚠ ItemChecked fires while the list is being filled, which would save the config once per
        // mod and fight the fill. _filling turns it off for the duration.
        _mods.ItemChecked += (_, _) => { if (!_filling) Dirty(); };
        modsPage.Controls.Add(_mods);

        BuildFixes(fixesPage);
        BuildShading(shadingPage);
        BuildAchievements(achvPage);
        BuildAbout(aboutPage);

        // ── the two switches that actually do something in this build ──────────────────────
        //
        // ⚠ NOT THE DEV-CONSOLE TICK. The HTML interface still has one, and it is left over from
        // the Python worker: the C# overlay carries the console itself and always installs it, so
        // a tick that gates nothing would be a lie on a window whose whole point is that it works.
        Switch(_popups, "Achievement popups in game", new Point(pad, pad + 448),
               "enable_achievement_popup", true);
        Switch(_levels, "Custom levels in the game's menu", new Point(pad + 240, pad + 448),
               "enable_custom_levels_menu", true);

        Style(_folder, "Open mods folder", new Point(pad, pad + 480), 136);
        _folder.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _folder.Click += (_, _) => _api.open_mods_folder();
        Controls.Add(_folder);

        Style(_full, "Full interface", new Point(pad + 530, pad + 480), 110);
        _full.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _full.Click += (_, _) => OpenFullInterface();
        Controls.Add(_full);

        Style(_play, "Play", new Point(pad + 652, pad + 476), 208, 34);
        _play.BackColor = Accent;
        _play.Font = new Font("Segoe UI Semibold", 10f);
        _play.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _play.Click += async (_, _) => await Play();
        Controls.Add(_play);

        _status.Text = "";
        _status.ForeColor = Dim;
        _status.AutoSize = false;
        _status.Location = new Point(pad, pad + 518);
        _status.Size = new Size(860, 34);
        _status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_status);
    }

    // ── tabs, hand-made ─────────────────────────────────────────────────────────────────────
    //
    // ⚠ A TabControl CANNOT BE MADE DARK. OwnerDrawFixed hands over the tab ITEMS and nothing
    // else: the strip they sit on, and the empty space beside them, stay the system colour, so a
    // near-black window got a white band across the middle of it. Two buttons and a panel do the
    // same job with nothing the OS insists on painting — and a "tab" that is a button is also
    // what the rest of this window already is.
    readonly Panel _body = new();
    readonly FlowLayoutPanel _strip = new();
    readonly List<(Button Tab, Panel Page)> _pages = [];

    Panel AddPage(string title)
    {
        var page = new Panel { Dock = DockStyle.Fill, BackColor = Back, Visible = _pages.Count == 0 };
        var tab = new Button
        {
            Text = title, Width = 104, Height = 28, FlatStyle = FlatStyle.Flat,
            BackColor = _pages.Count == 0 ? Panel : Back,
            ForeColor = _pages.Count == 0 ? Ink : Dim,
            Margin = new Padding(0, 0, 4, 0),
        };
        tab.FlatAppearance.BorderSize = 0;
        var mine = _pages.Count;
        tab.Click += (_, _) => Show(mine);
        _strip.Controls.Add(tab);
        _body.Controls.Add(page);
        _pages.Add((tab, page));
        return page;
    }

    void Show(int which)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            var (tab, page) = _pages[i];
            bool on = i == which;
            page.Visible = on;
            tab.BackColor = on ? Panel : Back;
            tab.ForeColor = on ? Ink : Dim;
            if (on) page.BringToFront();
        }
    }

    // ── the fixes ───────────────────────────────────────────────────────────────────────────
    //
    // ⚠ TWO, NOT FIVE. The old interface lists OpenAL, DXVK and NVIDIA ambient occlusion as well,
    // and in THIS launcher all three are `NotYet(...)` — the backend never implemented them, so
    // the buttons answer with an error. Only the two byte patches are real (Fixes.Defs), so only
    // those are offered here. The others come back as they are implemented, not before.
    readonly Dictionary<string, CheckBox> _fixBoxes = [];
    readonly Dictionary<string, Label> _fixState = [];

    static readonly (string Id, string Name, string What)[] FixList =
    [
        ("hidfix", "Input polling stutter fix",
         "The small freeze every ~2 seconds. The game stalls its own update loop re-polling input\n" +
         "devices (~110 ms with the GPU idle, which is why DXVK does not help). One byte in\n" +
         "ninja.exe skips that call, and turning it off restores the original exactly."),
        ("nullfix", "Allow removing enemies from custom levels",
         "Only needed if you build levels. Switching an enemy off crashes the load, because the\n" +
         "game writes a back-pointer through a null pointer. Sixteen bytes are rewritten with a\n" +
         "null test, so shipped levels behave exactly as before."),
    ];

    void BuildFixes(Panel page)
    {
        var intro = new Label
        {
            Text = "Fixes change only the game folder — nothing is installed on your PC and no "
                 + "administrator rights are needed. Close the game before changing one.",
            ForeColor = Dim, AutoSize = false, Location = new Point(8, 8), Size = new Size(830, 34),
        };
        page.Controls.Add(intro);

        int y = 50;
        foreach (var (id, name, what) in FixList)
        {
            var box = new CheckBox
            {
                Text = name, Location = new Point(8, y), AutoSize = true,
                ForeColor = Ink, Font = new Font("Segoe UI Semibold", 9.5f),
            };
            box.CheckedChanged += (_, _) => { if (!_filling) ApplyFix(id, box.Checked); };
            page.Controls.Add(box);
            _fixBoxes[id] = box;

            var state = new Label
            {
                Text = "", Location = new Point(640, y + 1), AutoSize = true, ForeColor = Dim,
            };
            page.Controls.Add(state);
            _fixState[id] = state;

            page.Controls.Add(new Label
            {
                Text = what, Location = new Point(28, y + 22), AutoSize = false,
                Size = new Size(810, 56), ForeColor = Dim,
            });
            y += 92;
        }
    }

    void ApplyFix(string id, bool on)
    {
        try
        {
            var r = JsonSerializer.SerializeToNode(_api.set_fix_enabled(id, on))?.AsObject();
            bool ok = r?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            Status(ok ? (on ? "Fix turned on." : "Fix turned off.")
                      : r?["error"]?.ToString() ?? "That fix could not be changed.");
        }
        catch (Exception e) { Status("That fix could not be changed: " + e.Message); }
        ReadFixes();
    }

    /// <summary>Read each fix's real state out of the game's files, not out of a setting.</summary>
    void ReadFixes()
    {
        bool was = _filling;
        _filling = true;
        try
        {
            foreach (var (id, _, _) in FixList)
            {
                var st = JsonSerializer.SerializeToNode(_api.fix_status(id))?.AsObject();
                bool installed = st?["installed"] is JsonValue iv && iv.TryGetValue<bool>(out var i) && i;
                bool enabled = st?["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var e2) && e2;
                bool partial = st?["partial"] is JsonValue pv && pv.TryGetValue<bool>(out var p) && p;
                if (_fixBoxes.TryGetValue(id, out var box))
                {
                    box.Checked = enabled;
                    box.Enabled = installed;
                }
                if (_fixState.TryGetValue(id, out var lab))
                    lab.Text = !installed ? "no ninja.exe found yet"
                             : partial ? "on in one copy only"
                             : enabled ? "on" : "off";
            }
        }
        catch { }
        finally { _filling = was; }
    }

    // ── about ───────────────────────────────────────────────────────────────────────────────
    void BuildAbout(Panel page)
    {
        var text = new Label
        {
            Text = $"Mini Ninjas Magic Mod Launcher {Api.CurrentVersion}\n\n"
                 + "This window is drawn by Windows itself, so it needs no display engine and "
                 + "cannot fail to open.\n\n"
                 + "Mods install into a copy of the game, never over your Steam files.",
            ForeColor = Ink, AutoSize = false, Location = new Point(8, 10), Size = new Size(830, 90),
        };
        page.Controls.Add(text);

        int x = 8;
        foreach (var (label, url) in new[]
                 {
                     ("Discord", "https://discord.gg/jyeXEbWUTk"),
                     ("GameBanana", "https://gamebanana.com/games/16519"),
                     ("YouTube", "https://www.youtube.com/@minininjasmodding"),
                 })
        {
            var b = new Button();
            Style(b, label, new Point(x, 110), 110);
            b.Click += (_, _) => _api.open_url(url);
            page.Controls.Add(b);
            x += 120;
        }

        _engineLine.Text = "";
        _engineLine.ForeColor = Dim;
        _engineLine.AutoSize = false;
        _engineLine.Location = new Point(8, 150);
        _engineLine.Size = new Size(830, 120);
        page.Controls.Add(_engineLine);
    }

    readonly Label _engineLine = new();

    /// <summary>A checkbox bound to one key under config.shader, saved the moment it moves.</summary>
    void Switch(CheckBox c, string text, Point at, string key, bool dflt)
    {
        c.Text = text;
        c.Location = at;
        c.AutoSize = true;
        c.ForeColor = Dim;
        c.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        c.Tag = key;
        c.CheckedChanged += (_, _) =>
        {
            if (_filling) return;
            Shader()[key] = c.Checked;
            Dirty();
        };
        _switchDefaults[key] = dflt;
        Controls.Add(c);
    }

    readonly Dictionary<string, bool> _switchDefaults = [];

    static void Style(Button b, string text, Point at, int w = 88, int h = 26)
    {
        b.Text = text;
        b.Location = at;
        b.Size = new Size(w, h);
        b.FlatStyle = FlatStyle.Flat;
        b.BackColor = Panel;
        b.ForeColor = Ink;
        b.FlatAppearance.BorderColor = Color.FromArgb(0x2c, 0x33, 0x3d);
    }

    // ── state ───────────────────────────────────────────────────────────────────────────────
    bool _filling;

    JsonObject Shader()
    {
        if (_cfg["shader"] is not JsonObject sh) { sh = new JsonObject(); _cfg["shader"] = sh; }
        return sh;
    }

    void Load()
    {
        try
        {
            _filling = true;
            var init = JsonSerializer.SerializeToNode(_api.get_init())!.AsObject();
            _cfg = init["config"]?.AsObject() ?? new JsonObject();
            _game.Text = _cfg["game_path"]?.ToString() ?? "";

            // ⚠ A FIRST RUN HAS NO CONFIG AND SO NO GAME FOLDER, and an empty box next to a Play
            // button is the one thing that makes a launcher look broken on the machine it was
            // just unpacked on. The same auto-detect the "Find it" button uses runs once, and
            // whatever it finds is a suggestion that is saved and can be overruled.
            if (_game.Text.Length == 0)
            {
                try
                {
                    var found = _api.auto_detect()?.ToString();
                    if (!string.IsNullOrWhiteSpace(found)) { _game.Text = found!; _cfg["game_path"] = found; }
                }
                catch { }
            }
            foreach (var c in new[] { _popups, _levels })
                if (c.Tag is string key)
                {
                    // ⚠ MISSING MEANS ON for both of these, which is what the backend does
                    // (AchvPopupOn treats an absent key as "never touched"). A checkbox that
                    // showed them off would have people turning on what is already on.
                    bool on = _switchDefaults.TryGetValue(key, out var d) && d;
                    if (Shader()[key] is JsonValue jv && jv.TryGetValue<bool>(out var b)) on = b;
                    c.Checked = on;
                }

            var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in _cfg["enabled_mods"]?.AsArray() ?? [])
                if (e is not null) enabled.Add(e.ToString());

            _rows.Clear();
            _mods.Items.Clear();
            foreach (var m in init["mods"]?.AsArray() ?? [])
            {
                if (m is not JsonObject row) continue;
                _rows.Add(row);
                string fn = row["filename"]?.ToString() ?? "";
                var it = new ListViewItem(row["name"]?.ToString() ?? fn) { Tag = fn };
                it.SubItems.Add(row["author"]?.ToString() ?? "");
                it.SubItems.Add(row["version"]?.ToString() ?? "");
                it.SubItems.Add(OneLine(row["desc"]?.ToString() ?? ""));
                it.Checked = enabled.Contains(fn);
                _mods.Items.Add(it);
            }

            ReadFixes();
            ReadShading();
            ReadAchievements();
            _engineLine.Text = "Display engine: "
                + (_engineProblem is null
                    ? "working on this machine — the old interface is still available."
                    : _engineProblem + "." + Environment.NewLine + Environment.NewLine
                      + "The full report was copied to your clipboard when the launcher started, "
                      + "and written to launcher.log. Sending it helps.");

            _full.Enabled = _engineProblem is null;
            Status(_mods.Items.Count == 0
                ? "No mods in the mods folder yet — put a .zip or .tpf in it and reopen."
                : $"{_mods.Items.Count} mod(s) found, {_mods.CheckedItems.Count} switched on.");
            if (_engineProblem is not null)
                Status("The full interface could not start: " + _engineProblem);
        }
        catch (Exception e) { Status("Could not read the mods: " + e.Message); }
        finally { _filling = false; }
    }

    static string OneLine(string s) =>
        s.Replace("\r", " ").Replace("\n", " ").Trim() is { Length: > 140 } long_
            ? long_[..140] + "…"
            : s.Replace("\r", " ").Replace("\n", " ").Trim();

    /// <summary>Write the config back the moment anything is touched.</summary>
    /// <remarks>
    /// ⚠ SAVED EAGERLY, because the overlay and the game read this file and a tick that was never
    /// written is a mod that silently does not load. The HTML interface does the same thing for
    /// the same reason.
    /// </remarks>
    void Dirty()
    {
        if (_filling) return;
        try
        {
            var on = new JsonArray();
            foreach (ListViewItem it in _mods.CheckedItems)
                if (it.Tag is string fn && fn.Length > 0) on.Add(fn);
            _cfg["enabled_mods"] = on;
            _api.save_cfg(_cfg.DeepClone());
        }
        catch (Exception e) { Status("Could not save the settings: " + e.Message); }
    }

    async Task Play()
    {
        if (!Directory.Exists(_game.Text) || !File.Exists(Path.Combine(_game.Text, "ninja.exe")))
        {
            Status("That folder has no ninja.exe in it — use Browse or Find it.");
            return;
        }
        Dirty();
        _play.Enabled = false;
        _play.Text = "Working…";
        try
        {
            var paths = new List<string>();
            foreach (ListViewItem it in _mods.CheckedItems)
            {
                var row = _rows.FirstOrDefault(r => r["filename"]?.ToString() == (it.Tag as string));
                var p = row?["path"]?.ToString();
                if (!string.IsNullOrEmpty(p)) paths.Add(p!);
            }
            var result = await _api.launch(_game.Text, [.. paths], _cfg["install_hash"]?.ToString(),
                                           _cfg["shader"]);
            var node = JsonSerializer.SerializeToNode(result)?.AsObject();
            bool ok = node?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            if (!ok) Status(node?["error"]?.ToString() ?? "The launch did not start.");
        }
        catch (Exception e) { Status("The launch failed: " + e.Message); }
        finally { _play.Enabled = true; _play.Text = "Play"; }
    }

    /// <remarks>
    /// Offered, not forced: on a machine where the engine works the HTML interface is still the
    /// complete one, so this window is a way in rather than a replacement — until the rest of it
    /// has moved over.
    /// </remarks>
    void OpenFullInterface()
    {
        try
        {
            var form = new MainForm(_api);
            form.FormClosed += (_, _) => { _api.Host = this; Load(); };
            Hide();
            form.ShowDialog(this);
            Show();
        }
        catch (Exception e)
        {
            Show();
            _api.Host = this;
            Status("The full interface could not open: " + e.Message);
        }
    }

    // ── ILauncherHost ───────────────────────────────────────────────────────────────────────
    public void Status(string msg)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => Status(msg)); }
            catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
            return;
        }
        _status.Text = msg;
    }

    /// <remarks>
    /// ⚠ THE ONE MESSAGE THAT MATTERS IS THE PLAY BUTTON COMING BACK. The backend re-enables it by
    /// pushing `window.__launchEnable()` at the page; without reading that here, a refused launch
    /// would leave this window's button greyed out forever.
    /// </remarks>
    public void CallJs(string js)
    {
        if (js.Contains("__launchEnable", StringComparison.Ordinal))
        {
            if (InvokeRequired) { try { BeginInvoke(() => CallJs(js)); } catch { } return; }
            _play.Enabled = true;
            _play.Text = "Play";
        }
    }

    public string? PickFolder(string title)
    {
        using var d = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
        return d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null;
    }

    // ── the achievement popup, which is this window's to draw ───────────────────────────────
    public void Achievement(Achv a, string? iconDataUri, string? soundFile)
    {
        AchievementToast.LastError = null;
        AchievementToast.Pop(this, a, ToastHost.Decode(iconDataUri), soundFile);
    }

    public void PlayUnlockSound(string? soundFile, int volume) =>
        AchievementToast.PlayUnlockSound(soundFile, volume);

    public string? LastAchievementError => AchievementToast.LastError;

    public string AchievementSoundStatus => AchievementToast.SoundStatus;

    public string? PickFile(string title, string filter)
    {
        using var d = new OpenFileDialog { Title = title, Filter = filter, Multiselect = false };
        return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null;
    }
}
