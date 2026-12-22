using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MiniNinjas.Launcher;

namespace MiniNinjas.Ava;

/// <summary>
/// The launcher interface, rebuilt from <c>ui/index.html</c> with no display engine under it.
/// </summary>
/// <remarks>
/// ⚠ THE BACKEND IS NOT TOUCHED. Every button calls the same <see cref="Api"/> method the page
/// called — <c>get_init</c>, <c>save_cfg</c>, <c>launch</c> — so this is a second face on the
/// same launcher, not a second launcher.
/// <para>
/// ⚠ get_init IS THE WHOLE STATE, deliberately: config, mods, wallpapers, logo and version in one
/// call, exactly what the page is handed on load. Reading the same thing the page reads is what
/// keeps the two honest about being the same interface.
/// </para>
/// </remarks>
public partial class MainWindow : Window
{
    /// <summary>The tab row, in the page's order.</summary>
    internal static readonly string[] TabNames =
        ["MODS", "BROWSE", "INVENTORY", "FEATURES", "SHADERS", "FIXES", "ACHIEVEMENTS", "UPDATES", "SOCIALS", "PROFILE", "ADMIN"];

    internal readonly Api Api = new();
    internal JsonObject Config = new();
    internal JsonArray Mods = [];
    /// <summary>The mod packs (Api.DiscoverPacks): one row each in Mods, their mods under them.</summary>
    internal JsonArray Packs = [];
    readonly List<Button> _tabs = [];
    int _active;

    public MainWindow()
    {
        InitializeComponent();
        Opened += (_, _) => DarkTitleBar();
        Api.Host = new LauncherHost(this);

        BuildTabs();
        LoadState();
        ShowTab(Math.Max(0, Array.IndexOf(TabNames, Program.StartTab.ToUpperInvariant())));

        if (this.FindControl<Button>("LaunchButton") is { } go) go.Click += async (_, _) => await Launch();
        SetUpPlayMode();
        if (this.FindControl<Button>("Gear") is { } gear)
            gear.Click += async (_, _) => await new SettingsDialog(this).ShowDialog(this);
        if (this.FindControl<Button>("Account") is { } account)
            account.Click += async (_, _) => { if (LoggedIn is null) await new LoginDialog(this).ShowDialog(this); };
        if (this.FindControl<Button>("Friends") is { } friends)
            friends.Click += (_, _) => { if (FriendsPanel.IsOpen) FriendsPanel.Close(); else FriendsPanel.Open(this); };
        if (this.FindControl<Button>("Admin") is { } admin) admin.Click += (_, _) => AdminPage.Open(this);
        ShowAccount();
        FriendsPanel.Apply(this);       // "Always show the friends list"
        // the online accounts' check-in: a new profile, a picture that arrived, logged out by the server
        Api.AccountsChanged += () => Dispatcher.UIThread.Post(AccountsChanged);
        // signed in with Steam the first time and closed before the welcome was done: it comes back
        Opened += async (_, _) => await Welcome();

        // ⚠ "drag a .zip here" is what the empty list says, so it has to be true of the window
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
        });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            foreach (var f in e.Data.GetFiles() ?? [])
                if (f.TryGetLocalPath() is { } p &&
                    (p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                     p.EndsWith(".tpf", StringComparison.OrdinalIgnoreCase)))
                    AddModFile(p);
        });

        Closed += (_, _) => Api.StopAchievementWatch();
        Closed += (_, _) => { try { Api.Accounts.MarkSeen(); } catch { } };     // "last online" on friends' lists
        Api.StartAchievementWatch();
        StartWatching();
        // a pack zip put in mods/ while the launcher was closed: unpacked now
        Opened += async (_, _) => { await UnpackPacks(); await CheckUpdates(false); };

        // the launch before this one was stopped half way (Defender can close the launcher itself)
        Opened += async (_, _) =>
        {
            var text = await Task.Run(Api.unfinished_launch);
            if (text is not null) ShowProblem("Windows stopped the last launch", text);
        };
    }

    /// <summary>A box over the window: what went wrong, with a Copy button.</summary>
    internal void ShowProblem(string title, string text)
    {
        SetStatus(title);
        try { if (IsVisible) _ = new ProblemDialog(title, text).ShowDialog(this); }
        catch (Exception e) { SetStatus(title + " (" + e.Message + ")"); }
    }

    void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    /// <summary>
    /// The title bar, dark, the same four attributes the WinForms window sets.
    /// </summary>
    /// <remarks>
    /// ⚠ A DARK APP DOES NOT GET A DARK CAPTION FOR FREE, whatever draws the inside of the window:
    /// the caption belongs to Windows. Left alone it is light and Mica samples the desktop through
    /// it. Windows-only by nature, so on Linux the call simply never happens.
    /// </remarks>
    void DarkTitleBar()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (TryGetPlatformHandle() is not { } h || h.Handle == IntPtr.Zero) return;
            void Set(int attr, int value) { DwmSetWindowAttribute(h.Handle, attr, ref value, sizeof(int)); }
            Set(20, 1);                                   // immersive dark mode
            Set(38, 1);                                   // backdrop: none
            Set(35, (0x1a << 16) | (0x16 << 8) | 0x14);   // caption, COLORREF = 0x00BBGGRR
            Set(36, (0xef << 16) | (0xe9 << 8) | 0xe6);   // caption text
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // ── tabs ────────────────────────────────────────────────────────────────────────────────
    void BuildTabs()
    {
        if (this.FindControl<ItemsControl>("Tabs") is not { } host) return;
        for (int i = 0; i < TabNames.Length; i++)
        {
            int which = i;
            // ⚠ the content is a TextBlock so it can carry the page's letter-spacing (.07em on
            // a 12px tab = 0.84px); a Button has no such property of its own.
            var b = new Button
            {
                Content = new TextBlock { Text = TabNames[i], LetterSpacing = 0.84 },
            };
            b.Classes.Add("tab");
            // the row is full, and only admins have this page: the Admin button at the top opens it
            if (TabNames[i] == "ADMIN") b.IsVisible = false;
            // the PROFILE tab itself is always your own profile (a friend's is opened from Friends)
            b.Click += (_, _) =>
            {
                if (TabNames[which] == "PROFILE") { ProfilePage.Mine(); AdminPage.Opened = null; }
                if (TabNames[which] == "INVENTORY") Inventory.Mine();     // (likewise your own inventory)
                ShowTab(which);
            };
            _tabs.Add(b);
        }
        host.ItemsSource = _tabs;
    }

    internal void ShowTab(int which)
    {
        if (which < 0 || which >= _tabs.Count) which = 0;
        _active = which;
        if (TabNames[which] != "PROFILE")
        {
            ReleaseWallpaper();     // the PROFILE page holds it itself
            ProfilePage.Mine();     // and coming back shows your own profile, not the friend's you were looking at
        }
        if (TabNames[which] != "INVENTORY") Inventory.Mine();
        // (the way back to the admins' list lasts while looking at that player: their profile, their inventory)
        if (TabNames[which] is not ("PROFILE" or "INVENTORY" or "ADMIN")) AdminPage.Opened = null;
        for (int i = 0; i < _tabs.Count; i++)
            _tabs[i].Classes.Set("active", i == which);
        this.FindControl<Button>("Admin")?.Classes.Set("active", TabNames[which] == "ADMIN");
        if (this.FindControl<ContentControl>("PanelHost") is { } host)
            host.Content = Panels.Build(this, which);
    }

    /// <summary>Rebuild the panel that is showing, after something changed underneath it.</summary>
    internal void RefreshTab() => ShowTab(_active);

    /// <summary>Rebuild the panel only if it is this one that is showing.</summary>
    internal void RefreshIf(string tab) { if (TabNames[_active] == tab) RefreshTab(); }

    // ── the account ─────────────────────────────────────────────────────────────────────────
    MiniNinjas.Launcher.AccountRow? LoggedIn
    {
        get { try { return Api.Accounts.Me; } catch { return null; } }
    }

    /// <summary>The button at the top: "Log in", or who is logged in (picture, display name, and a menu).</summary>
    bool _welcoming;

    /// <summary>
    /// A first Steam sign-in: the player picks their @name and makes their profile (<see cref="ProfileDialog"/> as the
    /// welcome). Closing it without finishing logs them out.
    /// </summary>
    internal async Task Welcome()
    {
        if (_welcoming || !Api.Accounts.NeedsSetup) return;
        _welcoming = true;
        try { await new ProfileDialog(this, welcome: true).ShowDialog(this); }
        finally { _welcoming = false; }
    }

    /// <summary>The online accounts changed by themselves (<see cref="Api.AccountsChanged"/>).</summary>
    void AccountsChanged()
    {
        var before = _shownKey;
        ShowAccount();
        if (before is not null && LoggedIn is null)
        {
            Inventory.Mine();
            RefreshIf("INVENTORY");     // (multiplayer items lock)
            // (banned by an admin: the server's words, else the plain one)
            SetStatus(Api.Accounts.GoneWhy ?? "You were logged out. Log in again.");
        }
        // items or outfits came from the server (a gift, one taken away, another player's): the Inventory shows them
        else if (Api.Accounts.ItemsStamp != _itemsStamp)
        {
            _itemsStamp = Api.Accounts.ItemsStamp;
            try { if (Api.WardrobeOpen) Api.Wardrobe.Refit(); } catch { }
            RefreshIf("INVENTORY");
        }
        // an admin turned the server off (said once), or back on
        bool closed = Api.Accounts.ServerClosed;
        if (closed != _serverClosed)
        {
            _serverClosed = closed;
            SetStatus(closed ? "The server is turned off for now. You stay logged in; it works again when an admin turns it back on."
                             : "The server is back on.");
        }
        // (an account that still has no @name: the welcome, e.g. one made before the welcome existed)
        if (Api.Accounts.NeedsSetup) _ = Welcome();
    }

    int _itemsStamp;
    bool _serverClosed;

    string? _shownKey;

    internal void ShowAccount()
    {
        _shownKey = LoggedIn?.Key;
        ShowEnvironment();
        if (this.FindControl<Button>("Account") is not { } b) return;
        if (_tabs.Count > 0) RefreshIf("PROFILE");      // the page shows the same profile
        // multiplayer items are the account's: another one logged in (or none) wears its own
        try { if (Api.WardrobeOpen && Api.Wardrobe.Refit()) RefreshIf("INVENTORY"); } catch { }
        FriendsPanel.Refresh(this);                     // and the friends list who is logged in
        bool admin = false;
        try { admin = LoggedIn is not null && Api.Accounts.AmAdmin; } catch { }
        if (this.FindControl<Button>("Admin") is { } ab) ab.IsVisible = admin;
        // (logged out, or not an admin any more, with the admin page open; or another admin logged in)
        if (_tabs.Count > 0 && TabNames[_active] == "ADMIN" && (!admin || !AdminPage.Mine(this))) ShowTab(admin ? _active : 0);
        var me = LoggedIn;
        var profile = me is null ? null : Api.Accounts.MyProfile;
        ShowFriendsButton();
        if (me is null || profile is null)
        {
            b.Content = "Log in";
            b.ClearValue(Button.PaddingProperty);
            b.Flyout = null;
            FriendsPanel.Close();
            return;
        }
        ProfilePage.KeepShowcase(this);     // what friends see of your achievements
        var pic = Api.Accounts.PictureFile(profile) is { } f ? ProfileDialog.Load(f) : null;
        b.Content = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                ProfileDialog.Avatar(pic, profile.Display, 20),
                new TextBlock
                {
                    Text = profile.Display + "  ▾",
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    MaxWidth = 200,
                    TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
                },
            },
        };
        b.Padding = new Avalonia.Thickness(8, 5, 14, 5);
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = "Logged in as " + me.Name, IsEnabled = false });
        var mine = new MenuItem { Header = "Profile" };
        mine.Click += (_, _) => ShowTab(Array.IndexOf(TabNames, "PROFILE"));
        menu.Items.Add(mine);
        var friendsItem = new MenuItem { Header = "Friends" };
        friendsItem.Click += (_, _) => FriendsPanel.Open(this);
        menu.Items.Add(friendsItem);
        var edit = new MenuItem { Header = "Edit profile" };
        edit.Click += async (_, _) => await new ProfileDialog(this).ShowDialog(this);
        menu.Items.Add(edit);
        var settings = new MenuItem { Header = "Profile settings" };
        settings.Click += async (_, _) => await new ProfileDialog(this, settings: true).ShowDialog(this);
        menu.Items.Add(settings);
        menu.Items.Add(new Separator());
        var leave = new MenuItem { Header = "Log out" };
        leave.Click += (_, _) =>
        {
            Api.Accounts.Logout();
            Inventory.Mine();
            ShowAccount();
            RefreshIf("INVENTORY");     // (multiplayer items lock)
            SetStatus("Logged out.");
        };
        menu.Items.Add(leave);
        b.Flyout = menu;
    }

    /// <summary>The orange DEV tag at the top: which accounts are in use when they aren't Live (a developer's launcher only).</summary>
    void ShowEnvironment()
    {
        if (this.FindControl<Avalonia.Controls.Border>("DevTag") is not { } tag) return;
        AccountsEnv env;
        try { env = Api.AccountsEnv; } catch { return; }
        tag.IsVisible = Environments.DevBuild && env != AccountsEnv.Live;
        if (this.FindControl<TextBlock>("DevTagText") is { } t) t.Text = env == AccountsEnv.DevOnline ? "DEV · ONLINE" : "DEV · THIS PC";
        ToolTip.SetTip(tag, env == AccountsEnv.DevOnline
            ? "Test accounts on the test copy of the server. Settings changes it."
            : "Test accounts, only on this PC. Settings changes it. Players never see this.");
    }

    /// <summary>The Friends button at the top: hidden while logged out; the number of requests waiting in a green dot.</summary>
    void ShowFriendsButton()
    {
        if (this.FindControl<Button>("Friends") is not { } f) return;
        // ⚠ not while the list is always shown: it is already in sight
        if (LoggedIn is null || FriendsPanel.Docked(this)) { f.IsVisible = false; return; }
        int waiting = 0;
        try { waiting = Api.Accounts.RequestsToMe().Count; } catch { }
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 7 };
        row.Children.Add(new TextBlock { Text = "👥  Friends", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        if (waiting > 0)
            row.Children.Add(new Border
            {
                MinWidth = 18,
                Height = 18,
                CornerRadius = new Avalonia.CornerRadius(9),
                Background = Avalonia.Media.Brush.Parse("#4FA82A"),
                Padding = new Avalonia.Thickness(5, 0),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = waiting > 99 ? "99+" : waiting.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    FontSize = 11,
                    FontWeight = Avalonia.Media.FontWeight.Bold,
                    Foreground = Avalonia.Media.Brushes.White,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                },
            });
        f.Content = row;
        ToolTip.SetTip(f, waiting > 0 ? $"Friends ({waiting} {(waiting == 1 ? "request" : "requests")} waiting)" : "Friends");
        f.IsVisible = true;
    }

    /// <summary>Friends changed (a request, accept, remove, block): the button at the top, the profile and the list follow.</summary>
    internal void FriendsChanged() => ShowAccount();

    // ── state ───────────────────────────────────────────────────────────────────────────────
    internal void LoadState()
    {
        try
        {
            var init = JsonSerializer.SerializeToNode(Api.get_init())!.AsObject();
            Config = init["config"]?.AsObject() ?? new JsonObject();
            Mods = init["mods"]?.AsArray() ?? [];
            Packs = init["packs"]?.AsArray() ?? [];

            // ⚠ THE LOGO COMES FROM THE BACKEND, NOT FROM logo.png: Api.LogoUri knocks the white
            // box out of the artwork and scales it, which is why the page's logo sits on the dark
            // bar with no rectangle around it. Loading the file directly brings the box back.
            if (init["logo"]?.ToString() is { Length: > 0 } logo &&
                Decode(logo) is { } logoBmp && this.FindControl<Image>("Logo") is { } lg)
                lg.Source = logoBmp;

            // ⚠ ALL OF THEM, NOT THE FIRST. The page cycles the wallpapers every so often and
            // that rotation is half of what the launcher looks like; one still image is a
            // different interface wearing the same colours.
            _wallpapers.Clear();
            foreach (var u in init["bg_uris"]?.AsArray() ?? [])
                if (u?.ToString() is { Length: > 0 } uri && Decode(uri) is { } bmp) _wallpapers.Add(bmp);
            _wallIndex = 0;
            ApplyAppearance();
            ShowWallpaper();
            StartSlideshow();

            // the window's own icon (title bar, Alt+Tab): the logo beside the exe
            try
            {
                var ico = System.IO.Path.Combine(AppContext.BaseDirectory, "logo", "logo.ico");
                if (System.IO.File.Exists(ico)) Icon = new WindowIcon(ico);
            }
            catch { }

            if (init["version"]?.ToString() is { Length: > 0 } ver)
            {
                Title = "Mini Ninjas Magic Mod Launcher v" + ver;
                if (this.FindControl<TextBlock>("VersionChip") is { } chip) chip.Text = "v" + ver;
            }

            if (Config["author_name"]?.ToString() is { Length: > 0 } who &&
                this.FindControl<TextBlock>("WhoAmI") is { } w) w.Text = who;
        }
        catch (Exception e) { SetStatus("Could not read the launcher's settings: " + e.Message); }
    }

    // ── the wallpaper, as the page draws it ────────────────────────────────────────────────
    readonly List<Bitmap> _wallpapers = [];
    /// <summary>A picture of the game to show things over (the first wallpaper, so it stays the same).</summary>
    internal Bitmap? Scenery => _wallpapers.Count > 0 ? _wallpapers[0] : null;
    int _wallIndex;
    DispatcherTimer? _slideshow;

    /// <summary>
    /// The blur, dim and zoom the person has set, read from the same config keys as the page.
    /// </summary>
    /// <remarks>
    /// ⚠ THE BLUR NUMBER IS NOT THE SAME UNIT. The page's `ui_bg_blur` is CSS pixels; Avalonia's
    /// BlurEffect radius is a Gaussian radius, and 26 of one is nothing like 26 of the other — 26
    /// left the photograph perfectly legible where the page has it as a wash. Matched by eye at
    /// the default and scaled from there, which is the only honest way to convert between them.
    /// </remarks>
    void ApplyAppearance()
    {
        double blur = Num("ui_bg_blur", 26), dim = Num("ui_bg_dim", 55), zoom = Num("ui_bg_zoom", 125);
        foreach (var name in new[] { "Wallpaper", "WallpaperHoldImage" })
            if (this.FindControl<Image>(name) is { } img)
            {
                img.Effect = new Avalonia.Media.BlurEffect { Radius = Math.Clamp(blur * 2.8, 0, 200) };
                img.RenderTransform = new Avalonia.Media.ScaleTransform(zoom / 100.0, zoom / 100.0);
            }
        if (this.FindControl<Panel>("Dim") is { } d)
            d.Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Black,
                Math.Clamp(dim / 100.0 + 0.10, 0, 1));
    }

    double Num(string key, double fallback) =>
        Config[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;

    void ShowWallpaper()
    {
        if (_wallpapers.Count == 0) return;
        if (this.FindControl<Image>("Wallpaper") is { } img)
            img.Source = _wallpapers[_wallIndex % _wallpapers.Count];
    }

    /// <remarks>⚠ ONE TIMER, replaced rather than added to: LoadState runs again on every
    /// refresh, and a second timer per refresh means the wallpaper flickering faster and faster.
    /// </remarks>
    void StartSlideshow()
    {
        _slideshow?.Stop();
        if (_wallpapers.Count < 2 || _held) return;
        _slideshow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(18) };
        _slideshow.Tick += (_, _) => { if (_held) return; _wallIndex++; ShowWallpaper(); };
        _slideshow.Start();
    }

    bool _held;

    /// <summary>
    /// The PROFILE tab: the profile's banner fades in over the window's wallpaper and the slideshow stops (the author 2026-12-13:
    /// "fade into the banner one, stay the banner one untill i click back too another part of the launcher").
    /// <paramref name="colour"/> is drawn when there is no picture (a profile with neither banner nor picture).
    /// </summary>
    internal void HoldWallpaper(Bitmap? picture, Avalonia.Media.IBrush? colour)
    {
        if (this.FindControl<Border>("WallpaperHold") is not { } hold || this.FindControl<Image>("WallpaperHoldImage") is not { } img) return;
        _held = true;
        _slideshow?.Stop();
        img.Source = picture;
        hold.Background = picture is null ? colour : null;
        hold.Opacity = 1;
    }

    /// <summary>Back to the slideshow (any tab but PROFILE): the banner fades out.</summary>
    internal void ReleaseWallpaper()
    {
        if (!_held) return;
        _held = false;
        if (this.FindControl<Border>("WallpaperHold") is { } hold) hold.Opacity = 0;
        StartSlideshow();
    }

    /// <summary>Write the config back the way the page does — eagerly, on every change.</summary>
    internal void SaveConfig()
    {
        try { Api.save_cfg(Config.DeepClone()); }
        catch (Exception e) { SetStatus("Could not save: " + e.Message); }
    }

    internal JsonObject Shader
    {
        get
        {
            if (Config["shader"] is not JsonObject sh) { sh = new JsonObject(); Config["shader"] = sh; }
            return sh;
        }
    }

    internal string GamePath
    {
        get => Config["game_path"]?.ToString() ?? "";
        set { Config["game_path"] = value; SaveConfig(); }
    }

    internal HashSet<string> EnabledMods()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Config["enabled_mods"]?.AsArray() ?? [])
            if (e is not null) set.Add(e.ToString());
        return set;
    }

    /// <summary>The backend changed which mods are on (a skin was picked): the window's copy of the settings follows.</summary>
    internal void SyncEnabledMods()
    {
        var arr = new JsonArray();
        foreach (var fn in MiniNinjas.Launcher.Api.EnabledModNames()) arr.Add(fn);
        Config["enabled_mods"] = arr;
    }

    internal void SetEnabled(string filename, bool on) => SetEnabled([filename], on);

    /// <summary>Several mods on or off at once (a whole pack): one write of the settings.</summary>
    internal void SetEnabled(IEnumerable<string> filenames, bool on)
    {
        var set = EnabledMods();
        foreach (var filename in filenames) if (on) set.Add(filename); else set.Remove(filename);
        var arr = new JsonArray();
        foreach (var m in Mods)
        {
            var fn = m?["filename"]?.ToString() ?? "";
            if (fn.Length > 0 && set.Contains(fn)) arr.Add(fn);
        }
        Config["enabled_mods"] = arr;
        SaveConfig();
    }

    /// <summary>
    /// Move a mod up or down the list, and keep the ENABLED order in step.
    /// </summary>
    /// <remarks>
    /// ⚠ THE ORDER THAT MATTERS IS THE ENABLED ONE. The page's own `move()` reorders its local
    /// list and then writes `enabled_mods` in that new order — nothing else is persisted — and
    /// that array is what reaches `launch()`, so a mod later in it overrides an earlier one. The
    /// visible order of DISABLED mods is cosmetic until they are switched on.
    /// <para>
    /// ⚠ The array is rebuilt from clones rather than shuffled in place: a JsonNode belongs to one
    /// parent, so removing and re-inserting the same node throws.
    /// </para>
    /// </remarks>
    internal void MoveMod(int from, int to)
    {
        if (from < 0 || from >= Mods.Count || to < 0 || to >= Mods.Count || from == to) return;
        var items = Mods.Select(n => n?.DeepClone()).ToList();
        var moved = items[from];
        items.RemoveAt(from);
        items.Insert(to, moved);

        var rebuilt = new JsonArray();
        foreach (var n in items) if (n is not null) rebuilt.Add(n);
        Mods = rebuilt;

        var on = EnabledMods();
        var order = new JsonArray();
        foreach (var m in Mods)
        {
            var fn = m?["filename"]?.ToString() ?? "";
            if (fn.Length > 0 && on.Contains(fn)) order.Add(fn);
        }
        Config["enabled_mods"] = order;
        SaveConfig();
        var movedFile = moved?["filename"]?.ToString() ?? "";
        if (on.Contains(movedFile)) _ = Task.Run(() => { try { Api.Wardrobe.Moved(movedFile); } catch { } });
        RefreshTab();
    }

    /// <summary>Add a mod file to the mods folder, the way the page's "add" does.</summary>
    internal void AddModFile(string path)
    {
        try
        {
            // (copied, not read into memory: a pack is hundreds of MB)
            var r = JsonSerializer.SerializeToNode(Api.add_mod_file(path))?.AsObject();
            bool ok = r?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            SetStatus(ok ? "Added " + Path.GetFileName(path)
                         : r?["error"]?.ToString() ?? "That file could not be added.");
            LoadState();
            RefreshTab();
            _ = UnpackPacks();
        }
        catch (Exception e) { SetStatus("That file could not be added: " + e.Message); }
    }

    // ── noticing changes made outside the launcher ──────────────────────────────────────────
    //
    // ⚠ THE PAGE POLLS, AND SO MUST THIS. Mods arrive in the folder from Mod Studio, from a
    // download, or by being dragged in — with no poll the list is a snapshot of whenever the
    // window opened, and a mod that is plainly in the folder appears not to exist.
    DispatcherTimer? _watch;
    string _modsSig = "";

    void StartWatching()
    {
        _modsSig = Sig();
        _watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _watch.Tick += (_, _) =>
        {
            var now = Sig();
            if (now == _modsSig) return;
            _modsSig = now;
            LoadState();
            RefreshTab();
            SetStatus("The mods folder changed — list refreshed.");
            _ = UnpackPacks();
        };
        _watch.Start();
    }

    bool _checkingUpdates;

    /// <summary>
    /// Which mods and packs have a newer file on GameBanana (Api.check_mod_updates): by itself at most every 6 hours, or
    /// now from the Mods tab's "Check for updates". Says what it found; the rows get their Update buttons.
    /// </summary>
    internal async Task CheckUpdates(bool force)
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        try
        {
            if (force) SetStatus("Looking for mod updates on GameBanana…");
            var r = JsonSerializer.SerializeToNode(await Api.check_mod_updates(force))?.AsObject();
            if (r is null || r["busy"] is not null) return;
            if (r["ok"]?.GetValue<bool>() != true)
            {
                if (force) SetStatusLast(r["error"]?.ToString() ?? "GameBanana could not be reached.");
                return;
            }
            int n = r["updates"]?.GetValue<int>() ?? 0, guesses = r["suggestions"]?.GetValue<int>() ?? 0;
            var names = (r["names"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            var linked = (r["linked"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            var said = new List<string>();
            if (n == 1) said.Add($"An update{(names.Count > 0 ? " for " + names[0] : "")} is on GameBanana: press Update on its row in Mods.");
            else if (n > 1) said.Add($"{n} mods have updates on GameBanana: press Update on their rows in Mods.");
            if (linked.Count > 0) said.Add("Found on GameBanana: " + string.Join(", ", linked) + ".");
            if (guesses > 0 && (force || r["cached"]?.GetValue<bool>() != true))
                said.Add(guesses == 1 ? "One mod might be on GameBanana: Mods asks if it is." : $"{guesses} mods might be on GameBanana: Mods asks if they are.");
            if (force && said.Count == 0) said.Add("Every mod from GameBanana is up to date.");
            if (said.Count > 0) SetStatusLast(string.Join(" ", said));
            if (force || r["cached"]?.GetValue<bool>() != true)
            {
                LoadState();
                RefreshTab();
            }
        }
        catch (Exception e) { if (force) SetStatusLast("The update check did not work: " + e.Message); }
        finally { _checkingUpdates = false; }
    }

    bool _unpackingPacks;

    /// <summary>
    /// A pack zip in mods/ (dropped in, added, or there since before): unpacked into a folder of its own, off the window's
    /// thread, and the zip into the Recycle Bin (Api.unpack_packs, ModPacks). A zip round one mod becomes that mod.
    /// </summary>
    internal async Task UnpackPacks()
    {
        if (_unpackingPacks) return;
        try
        {
            if (JsonSerializer.SerializeToNode(Api.packs_waiting())?["count"]?.GetValue<int>() is not > 0) return;
        }
        catch { return; }
        _unpackingPacks = true;
        try
        {
            SetStatus("Unpacking a mod pack…");
            var r = JsonSerializer.SerializeToNode(await Api.unpack_packs())?.AsObject();
            var said = new List<string>();
            foreach (var m in (r?["made"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var name = m["name"]?.ToString() ?? "";
                int adopted = m["adopted"] is JsonValue av && av.TryGetValue<int>(out var ad) ? ad : 0;
                said.Add(m["pack"]?.GetValue<bool>() == true
                    ? $"Unpacked the pack {name}: {m["mods"]} mods, under one row in Mods (the zip went to the Recycle Bin)."
                      + (adopted > 0 ? $" {adopted} of them were in mods/ on their own already: those copies went to the Recycle Bin too, and what was on or worn stays so." : "")
                    : $"{name} was a zip around one mod: it is in your mods list now.");
            }
            foreach (var p in (r?["problems"] as JsonArray ?? [])) said.Add("Could not unpack " + p);
            if (said.Count > 0) SetStatusLast(string.Join(" ", said));
            LoadState();
            RefreshTab();
            _modsSig = Sig();
        }
        catch (Exception e) { SetStatus("The pack could not be unpacked: " + e.Message); }
        finally { _unpackingPacks = false; }
    }

    string Sig()
    {
        try { return JsonSerializer.SerializeToNode(Api.mods_sig())?.ToJsonString() ?? ""; }
        catch { return ""; }
    }

    // ── launching ───────────────────────────────────────────────────────────────────────────
    /// <summary>The enabled mods' files, in the list's order (what Launch builds the game from).</summary>
    List<string> EnabledPaths()
    {
        var enabled = EnabledMods();
        var paths = new List<string>();
        foreach (var m in Mods)
        {
            var fn = m?["filename"]?.ToString() ?? "";
            var path = m?["path"]?.ToString() ?? "";
            if (fn.Length > 0 && path.Length > 0 && enabled.Contains(fn)) paths.Add(path);
        }
        return paths;
    }

    /// <summary>
    /// The Inventory changed: if the game is running, it changes there too, without a relaunch (Api.LiveUpdate).
    /// Returns whether the game is running, so the page can say "in the game" instead of "press Launch".
    /// </summary>
    internal bool LiveUpdate()
    {
        var game = GamePath;
        // (a Vanilla game wears nothing of the Inventory; Vanilla++ wears it)
        if (game.Length == 0 || !Api.LiveAllowed || !MiniNinjas.Launcher.Api.GameRunning()) return false;
        Api.LiveUpdate(game, [.. EnabledPaths()], text => Dispatcher.UIThread.Post(() => SetStatus(text)));
        return true;
    }

    internal async Task Launch()
    {
        if (this.FindControl<Button>("LaunchButton") is not { } go) return;
        var game = GamePath;
        if (game.Length == 0 || !File.Exists(Path.Combine(game, "ninja.exe")))
        {
            SetStatus("Set the game folder first — Settings, or the Features tab.");
            return;
        }
        go.IsEnabled = false;
        go.Content = new TextBlock { Text = "Working…", LetterSpacing = 0.42 };
        if (this.FindControl<Button>("PlayMode") is { } pm) pm.IsEnabled = false;
        try
        {
            // ⚠ VANILLA TAKES NO MOD AT ALL, whatever is ticked in Mods (Api.launch leaves out the skins too). VANILLA++
            // takes only what the Inventory wears of them (the author 2026-12-21: "for vannila++ i want too keep inventory on")
            var mode = PlayModeKey;
            var paths = mode == "vanilla" ? [] : EnabledPaths();
            var result = await Api.launch(game, [.. paths], Config["install_hash"]?.ToString(), Config["shader"], mode);
            var node = JsonSerializer.SerializeToNode(result)?.AsObject();
            bool ok = node?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            if (!ok) ShowProblem("The game did not start", node?["error"]?.ToString() ?? "The launch did not start.");
        }
        catch (Exception e) { ShowProblem("The game did not start", e.Message); }
        finally { EnableLaunch(); }
    }

    internal void EnableLaunch()
    {
        if (this.FindControl<Button>("LaunchButton") is not { } go) return;
        go.IsEnabled = true;
        go.Content = new TextBlock { Text = "Launch", LetterSpacing = 0.42 };
        if (this.FindControl<Button>("PlayMode") is { } pm) pm.IsEnabled = true;
    }

    // ── how to play: the arrow left of Launch (the author 2026-12-21) ──────────────────────────────
    /// <summary>The choices: what the config keeps (<c>play_mode</c>), what the button says, what it means.</summary>
    internal static readonly (string Key, string Name, string What)[] PlayModes =
    [
        ("modded", "Modded", "The mods that are on in Mods, and what you wear in Inventory."),
        ("vanilla", "Vanilla", "The game as it shipped: no mods, no skins, no snowballs. The console and Fixes stay."),
        ("vanillapp", "Vanilla++", "The game as it shipped, with Snowballs, Vanilla Enhanced, the two flasks and what you wear in Inventory "
                                   + "(skins and crosshair, no other mods), and damage set to: cherry bomb 50, time bomb 80, "
                                   + "aimed arrows 35, darts 15."),
    ];

    internal string PlayModeKey => Config["play_mode"]?.ToString() is ("vanilla" or "vanillapp") and var m ? m : "modded";

    void SetUpPlayMode() => ShowPlayMode();

    /// <summary>The button says the choice, and its menu (opened by the button itself) ticks it.</summary>
    void ShowPlayMode()
    {
        if (this.FindControl<Button>("PlayMode") is not { } b) return;
        var now = PlayModeKey;
        var mode = PlayModes.First(p => p.Key == now);
        b.Content = new TextBlock { Text = mode.Name + "  ▾", LetterSpacing = 0.42, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        ToolTip.SetTip(b, "How Launch plays the game: " + mode.What);
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedRight };
        foreach (var (key, name, what) in PlayModes)
        {
            var head = new StackPanel { Spacing = 1, Margin = new Avalonia.Thickness(0, 3) };
            head.Children.Add(new TextBlock { Text = (key == now ? "✓  " : "") + name, FontWeight = Avalonia.Media.FontWeight.Bold,
                                              Margin = new Avalonia.Thickness(key == now ? 0 : 19, 0, 0, 0) });
            head.Children.Add(new TextBlock { Text = what, FontSize = 11, Opacity = 0.7, MaxWidth = 340,
                                              TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Avalonia.Thickness(19, 0, 0, 0) });
            var item = new MenuItem { Header = head, Tag = key };
            var k = key;
            item.Click += (_, _) =>
            {
                Config["play_mode"] = k;
                SaveConfig();
                // (after the menu has closed: a new menu in its place while it is still open would not close)
                Dispatcher.UIThread.Post(ShowPlayMode);
                SetStatus($"Launch plays {PlayModes.First(p => p.Key == k).Name} now.");
            };
            menu.Items.Add(item);
        }
        b.Flyout = menu;
    }

    internal void SetStatus(string msg)
    {
        if (this.FindControl<TextBlock>("StatusLine") is { } s) s.Text = msg;
    }

    /// <summary>
    /// The last word on a long job (a download, an unpack): said after the progress lines still on their way.
    /// </summary>
    /// <remarks>
    /// ⚠ THE BACKEND'S PROGRESS COMES BY Dispatcher.Post (LauncherHost.Status), so a few of its lines can still be queued
    /// when the job's await returns. Said at once, "Unpacked the pack" was overwritten by "Unpacking Bow_Boko_Bow_mod…".
    /// Posted at Background priority, it comes after them.
    /// </remarks>
    internal void SetStatusLast(string msg) => Dispatcher.UIThread.Post(() => SetStatus(msg), DispatcherPriority.Background);

    /// <summary>A <c>data:</c> URI from the backend as a bitmap. Null for anything unreadable.</summary>
    internal static Bitmap? Decode(string dataUri)
    {
        try
        {
            int comma = dataUri.IndexOf(',');
            if (comma < 0) return null;
            using var ms = new MemoryStream(Convert.FromBase64String(dataUri[(comma + 1)..]));
            return new Bitmap(ms);
        }
        catch { return null; }
    }
}
