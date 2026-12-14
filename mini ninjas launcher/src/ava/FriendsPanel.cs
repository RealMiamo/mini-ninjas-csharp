using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiniNinjas.Launcher;

namespace MiniNinjas.Ava;

/// <summary>
/// The friends list: a panel that slides in from the right over the whole window, like Steam's friends window.
/// </summary>
/// <remarks>
/// The author 2026-12-13: "i need a way too add friends and browse their profile". Opened from the Friends button at the top, the
/// account menu, and Friends on the profile. Find a player by name or friend code, requests to accept, friends grouped by
/// Playing / In the launcher / Offline, blocked players at the bottom; a click on anyone opens their profile (ProfilePage).
/// <para>
/// ⚠ NOT A TAB: the ten tabs already fill the row at the window's normal width.
/// </para>
/// <para>
/// ALWAYS SHOWN, when Settings has "Always show the friends list" (the author 2026-12-13: "it might be better too allways show friends
/// list ... a setting too toggle that"): the same list in its own column on the right (MainWindow's FriendsDock), and the window
/// grows by that column so the tabs and pages keep their room (and shrinks back when it is switched off). No ✕ there, and the
/// Friends button at the top goes away: the list is always in sight.
/// </para>
/// <para>
/// ⚠ EVERYTHING IS ASKED OF <see cref="Accounts"/>, which is on this PC for now (see Friends.cs): a friend is another account
/// made here, and none of them can be online. The panel says so at the bottom.
/// </para>
/// </remarks>
internal static class FriendsPanel
{
    const double Wide = 340;
    static Panel? _layer;
    static Border? _shade, _drawer;
    static int _closing;
    static string _search = "";
    static string? _typed;
    static string _message = "";
    static bool _messageGood;

    internal static bool IsOpen => _layer?.IsVisible == true;

    // ── always shown, in a column of its own ──
    const double DockWide = 300, DockGap = 18, BaseMinWidth = 760;
    static bool _grown;

    /// <summary>The setting: the list always shows, in its own column on the right.</summary>
    internal static bool Docked(MainWindow w) => w.Config["friends_docked"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Put the list where the setting says (at start, and when Settings is saved).</summary>
    internal static void Apply(MainWindow w)
    {
        if (w.FindControl<Border>("FriendsDock") is not { } dock) return;
        bool on = Docked(w);
        if (on)
        {
            Close();
            dock.IsVisible = true;
            dock.Child = Content(w, docked: true);
        }
        else
        {
            dock.IsVisible = false;
            dock.Child = null;
        }
        // the window grows by the column (and shrinks back), so the tabs and the pages keep their room
        double extra = DockWide + DockGap, screen = ScreenWidth(w);
        if (on && !_grown)
        {
            _grown = true;
            w.MinWidth = Math.Min(BaseMinWidth + extra, screen);
            if (w.WindowState == WindowState.Normal) w.Width = Math.Min(w.Width + extra, screen);
        }
        else if (!on && _grown)
        {
            _grown = false;
            w.MinWidth = BaseMinWidth;
            if (w.WindowState == WindowState.Normal) w.Width = Math.Max(BaseMinWidth, w.Width - extra);
        }
    }

    /// <summary>How wide the screen the window is on is, in the window's own units (no limit when it can't be told).</summary>
    static double ScreenWidth(MainWindow w)
    {
        try
        {
            if ((w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary) is { } s) return s.WorkingArea.Width / s.Scaling;
        }
        catch { }
        return double.MaxValue;
    }

    internal static void Open(MainWindow w)
    {
        if (Docked(w))
        {
            // it is already showing: go to the search box
            Refresh(w);
            if (w.FindControl<Border>("FriendsDock") is { } d && d.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } box) box.Focus();
            return;
        }
        Make(w);
        _closing++;
        _layer!.IsVisible = true;
        Refresh(w);
        // the next frame, so the slide is seen
        Dispatcher.UIThread.Post(() =>
        {
            _shade!.Opacity = 1;
            _drawer!.RenderTransform = TransformOperations.Parse("translateX(0px)");
        }, DispatcherPriority.Render);
    }

    internal static void Close()
    {
        if (!IsOpen) return;
        int me = ++_closing;
        _shade!.Opacity = 0;
        _drawer!.RenderTransform = TransformOperations.Parse($"translateX({Wide}px)");
        DispatcherTimer.RunOnce(() => { if (me == _closing && _layer is not null) _layer.IsVisible = false; }, TimeSpan.FromMilliseconds(240));
        _search = "";
        _typed = null;
        _message = "";
    }

    /// <summary>Draw the list again, where it shows (after any change to friends, profiles or who is logged in).</summary>
    internal static void Refresh(MainWindow w)
    {
        if (Docked(w) && w.FindControl<Border>("FriendsDock") is { IsVisible: true } dock) dock.Child = Content(w, docked: true);
        if (IsOpen && _drawer is not null) _drawer.Child = Content(w, docked: false);
    }

    static void Make(MainWindow w)
    {
        if (_layer is not null) return;
        _shade = new Border
        {
            Background = Brush.Parse("#80000000"),
            Opacity = 0,
            Transitions = [new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(200) }],
        };
        _shade.PointerPressed += (_, _) => Close();
        _drawer = new Border
        {
            Width = Wide,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Brush.Parse("#F7121519"),
            BorderBrush = Brush.Parse("#1FFFFFFF"),
            BorderThickness = new Thickness(1, 0, 0, 0),
            RenderTransform = TransformOperations.Parse($"translateX({Wide}px)"),
            Transitions =
            [
                new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new CubicEaseOut() },
            ],
        };
        _layer = new Panel { IsVisible = false, Children = { _shade, _drawer } };
        LoginDialog.BoxColours(_layer.Resources);
        if (w.Content is Panel root) root.Children.Add(_layer);
        w.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (IsOpen && e.Key == Key.Escape) { Close(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
    }

    // ── what is in it ──
    static Control Content(MainWindow w, bool docked)
    {
        var acc = w.Api.Accounts;
        var dock = new DockPanel { Margin = docked ? new Thickness(14, 12, 10, 10) : new Thickness(18, 16, 18, 12) };

        var close = new Button
        {
            Content = "✕",
            FontSize = 14,
            Padding = new Thickness(9, 4),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Brush.Parse("#A6FFFFFF"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(close, "Close (Esc)");
        close.Click += (_, _) => Close();
        var friends = acc.Me is { } me0 ? acc.FriendsOf(me0.Key) : [];
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 12) };
        head.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Friends", FontSize = 20, FontWeight = FontWeight.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = friends.Count > 0 ? friends.Count.ToString(CultureInfo.InvariantCulture) : "", FontSize = 15, Foreground = Brush.Parse("#73FFFFFF"), VerticalAlignment = VerticalAlignment.Center },
            },
        });
        if (!docked)
        {
            Grid.SetColumn(close, 1);
            head.Children.Add(close);
        }
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);

        var note = new TextBlock
        {
            // (online, friends are anyone's: no note)
            IsVisible = acc.PasswordLogin,
            Text = "For now accounts live on this PC, so a friend is another account made here.",
            FontSize = 11,
            Foreground = Brush.Parse("#59FFFFFF"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        };
        DockPanel.SetDock(note, Dock.Bottom);
        dock.Children.Add(note);

        if (acc.Me is not { } me)
        {
            var login = Small("Log in", async () => { Close(); await new LoginDialog(w).ShowDialog(w); }, green: true);
            login.HorizontalAlignment = HorizontalAlignment.Left;
            dock.Children.Add(new StackPanel
            {
                Spacing = 12,
                Children = { Faint("Log in to add friends and see their profiles."), login },
            });
            return dock;
        }

        // your code, and finding a player
        var top = new StackPanel { Spacing = 0 };
        var code = Accounts.ShowCode(acc.FriendCode(me.Key));
        var copy = Small("Copy", async () =>
        {
            if (TopLevel.GetTopLevel(w)?.Clipboard is { } cb) { await cb.SetTextAsync(code.Replace(" ", "")); w.SetStatus("Your friend code is copied."); }
        });
        var codeLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 12) };
        codeLine.Children.Add(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Your friend code", FontSize = 11, Foreground = Brush.Parse("#73FFFFFF") },
                new SelectableTextBlock { Text = code, FontSize = 16, FontWeight = FontWeight.Bold, Foreground = Brushes.White, LetterSpacing = 1 },
            },
        });
        copy.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(copy, 1);
        codeLine.Children.Add(copy);
        top.Children.Add(codeLine);

        var box = LoginDialog.Box("Name or friend code");
        box.Text = _typed ?? _search;
        box.Margin = new Thickness(0, 0, 8, 0);
        if (docked) LoginDialog.BoxColours(box.Resources);
        // what is typed survives the list being drawn again (a change somewhere else redraws it)
        box.TextChanged += (_, _) => _typed = box.Text;
        void Find() { _search = box.Text ?? ""; _typed = null; _message = ""; Refresh(w); }
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Find(); e.Handled = true; } };
        var find = Small("Find", Find, green: true);
        find.VerticalAlignment = VerticalAlignment.Stretch;
        find.VerticalContentAlignment = VerticalAlignment.Center;
        var searchLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
        searchLine.Children.Add(box);
        Grid.SetColumn(find, 1);
        searchLine.Children.Add(find);
        top.Children.Add(searchLine);
        if (_message.Length > 0)
            top.Children.Add(new TextBlock { Text = _message, FontSize = 12, Foreground = Brush.Parse(_messageGood ? "#8BD968" : "#FF8F8F"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) });
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);

        // the lists
        var list = new StackPanel { Spacing = 2, Margin = new Thickness(0, 6, 6, 0) };
        if (_search.Trim().Length > 0)
        {
            var found = acc.FindPlayers(_search);
            list.Children.Add(Section("Players found", found.Count));
            if (found.Count == 0) list.Children.Add(Faint("Nobody with that name or friend code."));
            foreach (var p in found) list.Children.Add(Row(w, p, Found(w, p)));
            var clear = Panels.Link("Clear the search", () => { _search = ""; _typed = null; _message = ""; Refresh(w); });
            clear.HorizontalAlignment = HorizontalAlignment.Left;
            list.Children.Add(clear);
            list.Children.Add(new Border { Height = 8 });
        }

        var asked = acc.RequestsToMe();
        if (asked.Count > 0)
        {
            list.Children.Add(Section("Friend requests", asked.Count));
            foreach (var k in asked)
                if (acc.ProfileOf(k) is { } p)
                    list.Children.Add(Row(w, p, Buttons(
                        Small("Accept", () => Act(w, () => acc.Accept(k), $"You and {p.Display} are friends now."), green: true),
                        Decline(w, k, docked))));
        }

        bool playing = ProfilePage.Playing();
        var byState = friends
            .Select(k => (Key: k, Profile: acc.ProfileOf(k), State: acc.PresenceOf(k, playing)))
            .Where(x => x.Profile is not null)
            .OrderBy(x => x.Profile!.Display, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var inGame = byState.Where(x => x.State.Online && x.State.Playing).ToList();
        var here = byState.Where(x => x.State.Online && !x.State.Playing).ToList();
        var away = byState.Where(x => !x.State.Online).OrderByDescending(x => x.State.LastSeen).ToList();
        if (friends.Count == 0)
        {
            list.Children.Add(Section("Friends", 0));
            list.Children.Add(Faint("No friends yet. Find a player above by their name or friend code."));
        }
        foreach (var (title, group) in new[] { ("Playing", inGame), ("In the launcher", here), ("Offline", away) })
        {
            if (group.Count == 0) continue;
            list.Children.Add(Section(title, group.Count));
            foreach (var x in group) list.Children.Add(Row(w, x.Profile!, More(w, x.Key, x.Profile!), x.State));
        }

        var sent = acc.RequestsFromMe();
        if (sent.Count > 0)
        {
            list.Children.Add(Section("Waiting for an answer", sent.Count));
            foreach (var k in sent)
                if (acc.ProfileOf(k) is { } p)
                    list.Children.Add(Row(w, p, Small("Cancel", () => Act(w, () => acc.RemoveFriend(k), "")), sub: "Request sent"));
        }

        var blocked = acc.MyBlocks();
        if (blocked.Count > 0)
        {
            list.Children.Add(Section("Blocked", blocked.Count));
            foreach (var k in blocked)
                if (acc.ProfileOf(k) is { } p)
                    list.Children.Add(Row(w, p, Small("Unblock", () => Act(w, () => acc.Unblock(k), $"{p.Display} is not blocked any more.")), sub: "Blocked", open: false));
        }

        dock.Children.Add(Panels.Scroll(list));
        return dock;
    }

    /// <summary>Decline a request: the word in the slide-in panel, a ✕ in the narrower column.</summary>
    static Control Decline(MainWindow w, string key, bool narrow)
    {
        var b = Small(narrow ? "✕" : "Decline", () => Act(w, () => w.Api.Accounts.RemoveFriend(key), ""));
        if (narrow) { b.Padding = new Thickness(9, 5); ToolTip.SetTip(b, "Decline"); }
        return b;
    }

    /// <summary>The button beside a player found by the search: what can be done with them.</summary>
    static Control Found(MainWindow w, ProfileRow p)
    {
        var acc = w.Api.Accounts;
        return acc.RelationTo(p.Key) switch
        {
            Relation.Friends => Tag("✓ Friends", "#8BD968"),
            Relation.Sent => Tag("Request sent", "#A6FFFFFF"),
            Relation.Received => Small("Accept", () => Act(w, () => acc.Accept(p.Key), $"You and {p.Display} are friends now."), green: true),
            Relation.Blocked => Small("Unblock", () => Act(w, () => acc.Unblock(p.Key), $"{p.Display} is not blocked any more.")),
            _ => Small("Add", () => Ask(w, p), green: true),
        };
    }

    internal static void Ask(MainWindow w, ProfileRow p)
    {
        var problem = w.Api.Accounts.AskFriend(p.Key);
        var done = problem is null
            ? w.Api.Accounts.RelationTo(p.Key) == Relation.Friends ? $"You and {p.Display} are friends now." : $"Friend request sent to {p.Display}."
            : problem;
        _message = done;
        _messageGood = problem is null;
        w.SetStatus(done);
        w.FriendsChanged();
    }

    /// <summary>Do something to the friends, then say so and draw everything that shows friends again.</summary>
    static void Act(MainWindow w, Action change, string said)
    {
        change();
        _message = said;
        _messageGood = true;
        if (said.Length > 0) w.SetStatus(said);
        w.FriendsChanged();
    }

    static void Act(MainWindow w, Func<bool> change, string said) => Act(w, () => { change(); }, said);

    /// <summary>The ⋯ beside a friend: their profile, remove, block.</summary>
    static Control More(MainWindow w, string key, ProfileRow p)
    {
        var b = new Button
        {
            Content = "⋯",
            FontSize = 15,
            Padding = new Thickness(9, 1, 9, 4),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Brush.Parse("#99FFFFFF"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        b.Flyout = FriendMenu(w, key, p);
        return b;
    }

    /// <summary>What can be done to a friend: open their profile, remove them, block them.</summary>
    internal static MenuFlyout FriendMenu(MainWindow w, string key, ProfileRow p, bool withProfile = true)
    {
        var acc = w.Api.Accounts;
        var menu = new MenuFlyout();
        if (withProfile)
        {
            var view = new MenuItem { Header = "View profile" };
            view.Click += (_, _) => { Close(); ProfilePage.Show(w, key); };
            menu.Items.Add(view);
        }
        var things = new MenuItem { Header = "View inventory" };
        things.Click += (_, _) => { Close(); Inventory.ShowOf(w, key); };
        menu.Items.Add(things);
        var remove = new MenuItem { Header = "Remove friend" };
        // (asked first: the author 2026-12-14 "add a "are you sure you want too unfriend" and block")
        remove.Click += async (_, _) => { if (await ConfirmDialog.Unfriend(w, p.Display)) Act(w, () => acc.RemoveFriend(key), $"{p.Display} is not your friend any more."); };
        menu.Items.Add(remove);
        var block = new MenuItem { Header = "Block" };
        block.Click += async (_, _) => { if (await ConfirmDialog.Block(w, p.Display)) Act(w, () => acc.Block(key), $"You blocked {p.Display}."); };
        menu.Items.Add(block);
        return menu;
    }

    // ── one player ──
    /// <summary>A player's row: picture, name, what they are doing; a click opens their profile. <paramref name="right"/> sits at the end.</summary>
    static Control Row(MainWindow w, ProfileRow p, Control? right, Presence? state = null, string? sub = null, bool open = true)
    {
        var acc = w.Api.Accounts;
        string ink = state is { Online: true, Playing: true } ? "#8BD968" : state is { Online: true } ? "#7FB7DA" : "#B3FFFFFF";
        string line = sub ?? (state is null || state.Hidden ? "@" + (acc.AccountOf(p.Key)?.Name ?? p.Key) : Status(state));

        var pic = Picture(acc, p);
        var frame = new Border
        {
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(3),
            Background = Brush.Parse(state is { Online: true } ? ink : "#33FFFFFF"),
            Child = ProfileDialog.Avatar(pic, p.Display, 32, round: false),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 6, 0),
            Children =
            {
                new TextBlock { Text = p.Display, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse(state is { Online: true } ? ink : "#E6FFFFFF"), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = line, FontSize = 11.5, Foreground = Brush.Parse(state is { Online: true } ? ink : "#80FFFFFF"), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        g.Children.Add(frame);
        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        Control who = g;
        if (open)
        {
            var b = new Button
            {
                Content = g,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(b, "Open " + p.Display + "'s profile");
            b.Click += (_, _) => { Close(); ProfilePage.Show(w, p.Key); };
            who = b;
        }
        else who.Margin = new Thickness(4);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(who);
        if (right is not null)
        {
            right.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(right, 1);
            row.Children.Add(right);
        }
        return row;
    }

    /// <summary>A player's picture, read once per file (a new picture gets a new file name).</summary>
    internal static Bitmap? Picture(IAccounts acc, ProfileRow p)
    {
        if (acc.PictureFile(p) is not { } f) return null;
        if (_pictures.TryGetValue(f, out var have)) return have;
        var bmp = ProfileDialog.Load(f);
        if (bmp is not null) _pictures[f] = bmp;
        return bmp;
    }

    static readonly Dictionary<string, Bitmap> _pictures = [];

    /// <summary>"Playing Mini Ninjas", "In the launcher", "Last online 2 days ago".</summary>
    internal static string Status(Presence s) =>
        s.Online ? s.Playing ? "Playing Mini Ninjas" : "In the launcher"
        : s.LastSeen is { } t ? "Last online " + Ago(t) : "Offline";

    /// <summary>How long ago, in words: "just now", "5 minutes ago", "2 days ago", "on 3 March 2026".</summary>
    internal static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        static string N(int n, string one) => n == 1 ? "1 " + one + " ago" : n.ToString(CultureInfo.InvariantCulture) + " " + one + "s ago";
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return N((int)d.TotalMinutes, "minute");
        if (d.TotalDays < 1) return N((int)d.TotalHours, "hour");
        if (d.TotalDays < 30) return N((int)d.TotalDays, "day");
        return "on " + utc.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
    }

    // ── looks ──
    static Control Section(string title, int count) => new TextBlock
    {
        Text = count > 0 ? $"{title.ToUpperInvariant()}  ({count})" : title.ToUpperInvariant(),
        FontSize = 11,
        FontWeight = FontWeight.Bold,
        LetterSpacing = 0.8,
        Foreground = Brush.Parse("#73FFFFFF"),
        Margin = new Thickness(4, 12, 0, 4),
    };

    static Control Buttons(params Control[] items)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var c in items) s.Children.Add(c);
        return s;
    }

    static Control Tag(string text, string ink) => new TextBlock
    {
        Text = text,
        FontSize = 12,
        Foreground = Brush.Parse(ink),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 6, 0),
    };

    static TextBlock Faint(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        Foreground = Brush.Parse("#80FFFFFF"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(4, 2, 0, 2),
    };

    internal static Button Small(string text, Action click, bool green = false)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12.5,
            FontWeight = green ? FontWeight.Bold : FontWeight.Normal,
            Background = Brush.Parse(green ? "#276B0D" : "#26FFFFFF"),
            Foreground = Brushes.White,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 5),
            BorderThickness = new Thickness(0),
        };
        b.Click += (_, _) => click();
        return b;
    }
}
