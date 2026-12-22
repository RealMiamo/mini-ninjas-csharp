using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiniNinjas.Launcher;

namespace MiniNinjas.Ava;

/// <summary>
/// The Admin page: every player, A to Z by @name (the author 2026-12-15: "can you add a admin panel for admins only where you can
/// browse all users alphabeticly", in the launcher, not in Mod Studio). Above it, the online game servers when there are
/// any (<see cref="GameServersCard"/>).
/// </summary>
/// <remarks>
/// Opened from the Admin button at the top, which only an admin has. A click on a player opens their profile, where an
/// admin's ban, "Make admin" and items already are; the way back from there is this list, where it was left.
/// <para>
/// ⚠ THE SERVER DECIDES who is an admin, on every page asked for: the button is only a door. And it never says who is
/// online or was last online: only friends see that (the user agreement).
/// </para>
/// <para>
/// The list comes 100 at a time, more when it is scrolled near its end, and a picture only when its row is on screen.
/// </para>
/// </remarks>
internal static class AdminPage
{
    /// <summary>The player whose profile was opened from here: that page's way back is this list.</summary>
    internal static string? Opened { get; set; }

    // what is shown; kept while a profile is looked at. A row is a PlayerRow, or a string: a heading
    static readonly ObservableCollection<object> Rows = [];
    static IAccounts? _acc;
    static string? _me, _next, _heading, _problem;
    static string _letter = "", _search = "";
    static int _total, _all, _ticket;
    static bool _loading, _loaded;
    static Dictionary<string, int> _letters = [];

    // the controls showing now
    static ListBox? _list;
    static TextBlock? _count, _note;
    static WrapPanel? _bar;
    static TextBox? _box;

    static int Tab => Array.IndexOf(MainWindow.TabNames, "ADMIN");

    /// <summary>What is kept belongs to the admin who is logged in now.</summary>
    internal static bool Mine(MainWindow w) => ReferenceEquals(_acc, w.Api.Accounts) && _me == w.Api.Accounts.Me?.Key;

    /// <summary>The Admin button: everyone, from the start.</summary>
    internal static void Open(MainWindow w)
    {
        Forget();
        w.ShowTab(Tab);
    }

    /// <summary>Back from a player's profile: the list as it was left.</summary>
    internal static void Back(MainWindow w)
    {
        var key = Opened;
        w.ShowTab(Tab);
        if (_list is { } list && Rows.FirstOrDefault(r => r is PlayerRow p && p.Account.Key == key) is { } row)
            Dispatcher.UIThread.Post(() => list.ScrollIntoView(row), DispatcherPriority.Loaded);
    }

    static void Forget()
    {
        _ticket++;
        Rows.Clear();
        _next = _heading = _problem = null;
        _letter = _search = "";
        _total = _all = 0;
        _letters = [];
        _loading = _loaded = false;
    }

    public static Control Build(MainWindow w)
    {
        var acc = w.Api.Accounts;
        if (acc.Me is not { } me || !acc.AmAdmin) return Panels.Card("PLAYERS", Panels.Empty("Only admins can see this page."));
        Opened = null;
        if (!Mine(w)) Forget();
        (_acc, _me) = (acc, me.Key);

        _count = new TextBlock { FontSize = 11.5, Foreground = Brush.Parse("#80FFFFFF"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _note = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 10, 4, 4) };
        _box = LoginDialog.Box("Search by @name or display name");
        _box.Text = _search;
        LoginDialog.BoxColours(_box.Resources);
        // a moment after the last key, or at once with Enter
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        void Find()
        {
            wait.Stop();
            var text = (_box!.Text ?? "").Trim();
            if (text == _search) return;
            (_search, _letter) = (text, "");
            _ = Load(w, more: false);
        }
        wait.Tick += (_, _) => Find();
        _box.TextChanged += (_, _) => { wait.Stop(); wait.Start(); };
        _box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Find(); e.Handled = true; } };

        _bar = new WrapPanel();
        _list = List(w);
        var top = new StackPanel { Children = { _box, _bar, _note } };
        var hint = new TextBlock
        {
            Text = "Click a player to open their profile. Ban, Make admin and their items are there.",
            FontSize = 11, Foreground = Brush.Parse("#59FFFFFF"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 0, 0),
        };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(hint, Dock.Bottom);
        var body = new DockPanel { Margin = new Thickness(14, 12, 14, 10), Children = { top, hint, _list } };
        Show(w);
        if (!_loaded) _ = Load(w, more: false);
        var servers = GameServersCard.Build(w);
        var players = Panels.Card("PLAYERS", body, _count, Panels.Link("Refresh", () => _ = Load(w, more: false)));
        DockPanel.SetDock(servers, Dock.Top);
        return new DockPanel { Children = { servers, players } };
    }

    /// <summary>Ask for the list (the letter or search picked), or its next page.</summary>
    static async Task Load(MainWindow w, bool more)
    {
        if (more && (_next is null || _loading)) return;
        int ticket = ++_ticket;
        _loading = true;
        _problem = null;
        Show(w);
        var acc = w.Api.Accounts;
        var (letter, search, after) = (_letter, _search, more ? _next : null);
        PlayersPage? page;
        string? problem;
        // ⚠ an exception out of an async handler ends the launcher: nothing gets out of here
        try { (page, problem) = await Task.Run(() => acc.AllPlayers(letter, search, after)); }
        catch (Exception e) { (page, problem) = (null, "That did not work: " + e.Message); }
        if (ticket != _ticket) return;      // (something else was asked for since)
        _loading = false;
        _loaded = true;
        _problem = page is null ? problem ?? "That did not work. Try again in a moment." : null;
        if (!more) { Rows.Clear(); _heading = null; _next = null; }
        if (page is not null)
        {
            _next = page.Next;
            if (!more) (_total, _all, _letters) = (page.Total, page.All, page.Letters);
            foreach (var p in page.Players)
            {
                var h = HeadingOf(p.Account.Name);
                if (h != _heading) Rows.Add(_heading = h);
                Rows.Add(p);
            }
        }
        Show(w);
        if (!more && Rows.Count > 0 && _list is { } list) list.ScrollIntoView(0);
    }

    static string HeadingOf(string name) =>
        name.Length == 0 ? "NO @NAME YET" : char.IsAsciiLetter(name[0]) ? char.ToUpperInvariant(name[0]).ToString() : "0–9";

    /// <summary>The numbers, the letters and the line above the list, as things are now.</summary>
    static void Show(MainWindow w)
    {
        if (_count is null || _note is null || _bar is null) return;
        static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
        string everyone = N(_all) + (_all == 1 ? " player" : " players");
        _count.Text = !_loaded || _problem is not null && Rows.Count == 0 ? "" : _letter.Length > 0 || _search.Length > 0 ? N(_total) + " of " + everyone : everyone;

        var (text, bad) = _problem is { } p ? (p, true)
            : _loading && Rows.Count == 0 ? ("Getting the players…", false)
            : _loaded && !_loading && Rows.Count == 0 ? (_search.Length > 0 ? "Nobody is called that." : "Nobody here.", false) : ("", false);
        _note.Text = text;
        _note.IsVisible = text.Length > 0;
        _note.Foreground = Brush.Parse(bad ? "#FF8F8F" : "#80FFFFFF");

        _bar.Children.Clear();
        foreach (var letter in (string[])["", .. Enumerable.Range('a', 26).Select(c => ((char)c).ToString()), "0"])
        {
            int n = letter.Length == 0 ? _all : _letters.GetValueOrDefault(letter);
            bool on = _search.Length == 0 && _letter == letter;
            var b = new Button
            {
                Content = letter switch { "" => "All", "0" => "0–9", _ => letter.ToUpperInvariant() },
                Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 4), MinWidth = 26, HorizontalContentAlignment = HorizontalAlignment.Center,
                // (a letter nobody has: there, but not to press)
                IsEnabled = n > 0 || on || letter.Length == 0, Opacity = n > 0 || on || letter.Length == 0 ? 1 : 0.35,
            };
            b.Classes.Add("pill");
            b.Classes.Set("on", on);
            if (_loaded && n > 0) ToolTip.SetTip(b, (letter == "0" ? "@names that start with a number or a sign: " : "") + N(n) + (n == 1 ? " player" : " players"));
            b.Click += (_, _) =>
            {
                (_letter, _search) = (letter, "");
                if (_box is not null) _box.Text = "";
                _ = Load(w, more: false);
            };
            _bar.Children.Add(b);
        }
    }

    // ── the list ────────────────────────────────────────────────────────────────────────────

    static ListBox List(MainWindow w)
    {
        // a ListBox because it makes only the rows on screen; a row's own button does the rest, so nothing is ever "selected"
        var list = new ListBox
        {
            ItemsSource = Rows,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 4, 0, 0),
            ItemTemplate = new FuncDataTemplate<object>((r, _) => r switch { string h => Heading(h), PlayerRow p => Row(w, p), _ => null }, supportsRecycling: false),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>()) { Setters = { new Setter(TemplatedControl.PaddingProperty, new Thickness(0)), new Setter(InputElement.FocusableProperty, false) } });
        foreach (var state in new[] { ":pointerover", ":selected", ":pressed" })
            list.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(state).Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            {
                Setters = { new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent) },
            });
        list.ContainerPrepared += (_, e) => { if (e.Index >= Rows.Count - 20 && _next is not null) _ = Load(w, more: true); };
        return list;
    }

    static Control Heading(string text) => new TextBlock
    {
        Text = text, FontSize = 11, FontWeight = FontWeight.Bold, LetterSpacing = 0.8, Foreground = Brush.Parse("#73FFFFFF"), Margin = new Thickness(6, 12, 0, 4),
    };

    static Control Row(MainWindow w, PlayerRow r)
    {
        var acc = w.Api.Accounts;
        bool named = r.Account.Name.Length > 0;
        // (as it is now: they may have been banned or made admin since the list came)
        bool admin = named ? acc.IsAdmin(r.Account.Key) : r.Admin, banned = named ? acc.IsBanned(r.Account.Key) : r.Banned;

        var frame = new Border
        {
            Padding = new Thickness(2), CornerRadius = new CornerRadius(3), Background = Brush.Parse("#33FFFFFF"), VerticalAlignment = VerticalAlignment.Center,
            Child = ProfileDialog.Avatar(Pictures.GetValueOrDefault(r.Profile.Picture), r.Profile.Display, 34, round: false),
        };
        if (r.Profile.Picture.Length > 0 && !Pictures.ContainsKey(r.Profile.Picture)) _ = LoadPicture(acc, r.Profile, frame);

        var name = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { new TextBlock { Text = r.Profile.Display, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#E6FFFFFF"), VerticalAlignment = VerticalAlignment.Center } },
        };
        if (admin) name.Children.Add(Tag("ADMIN", "#276B0D"));
        if (banned) name.Children.Add(Tag("BANNED", "#9A2A2A"));
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0), ClipToBounds = true,
            Children = { name, new TextBlock { Text = named ? "@" + r.Account.Name : "Hasn't picked an @name yet", FontSize = 11.5, Foreground = Brush.Parse("#80FFFFFF") } },
        };
        TextBlock Side(string t) => new() { Text = t, FontSize = 12, Foreground = Brush.Parse("#80FFFFFF"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0) };
        var country = Side(Profiles.CountryName(r.Profile.Country) ?? "");
        var joined = Side(r.Account.Made == DateTime.MinValue ? "" : "Joined " + r.Account.Made.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture));
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,150,130"), Children = { frame, text, country, joined } };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(country, 2);
        Grid.SetColumn(joined, 3);
        // without an @name there is no profile page yet
        if (!named) { g.Margin = new Thickness(6, 4); g.Opacity = 0.75; return g; }

        var b = new Button
        {
            Content = g, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.Click += (_, _) => { Opened = r.Account.Key; ProfilePage.Show(w, r.Account.Key); };
        return b;
    }

    static Control Tag(string text, string colour) => new Border
    {
        Background = Brush.Parse(colour), CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 1), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = Brushes.White },
    };

    // ── pictures: only for rows on screen, a few at a time, kept small ──
    static readonly Dictionary<string, Bitmap> Pictures = [];
    static readonly SemaphoreSlim Gate = new(4);

    static async Task LoadPicture(IAccounts acc, ProfileRow p, Border frame)
    {
        try
        {
            await Gate.WaitAsync();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);      // (until the row is in the window)
                if (!frame.IsAttachedToVisualTree()) return;                                          // scrolled past already
                if (!Pictures.TryGetValue(p.Picture, out var bmp))
                {
                    bmp = await Task.Run(() =>
                    {
                        if (acc.WaitForPicture(p) is not { } file) return null;
                        using var s = File.OpenRead(file);
                        return Bitmap.DecodeToWidth(s, 72);
                    });
                    if (bmp is null) return;
                    Pictures[p.Picture] = bmp;
                }
                frame.Child = ProfileDialog.Avatar(bmp, p.Display, 34, round: false);
            }
            finally { Gate.Release(); }
        }
        catch { }       // (the letter stays in its place)
    }
}
