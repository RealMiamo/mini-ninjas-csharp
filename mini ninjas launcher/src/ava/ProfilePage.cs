using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MiniNinjas.Launcher;

namespace MiniNinjas.Ava;

/// <summary>
/// The PROFILE tab: the player's profile as a whole page, laid out like a Steam profile.
/// </summary>
/// <remarks>
/// The author 2026-12-13: "a profile tab that displays the profile as a full page. i like our current settings", then "more like steam
/// profiles ... current background as banners ... left and right of the profile can display banner like steam" and "the
/// speedrun link next too the name". The first version (round picture over a strip) is kept in
/// <c>archive/profile page 1 (round picture) 2026-12-13</c>.
/// <para>
/// The banner fills the whole tab and stays put; the profile is a column in the middle that scrolls over it, so the banner
/// shows on both sides. Header (picture, name + speedrun.com, country, About, achievements, Edit Profile) on a see-through
/// dark panel, then the showcase and a side column on a darker one.
/// </para>
/// <para>
/// ⚠ THIS PAGE ONLY SHOWS. Changing anything is the Profile box (<see cref="ProfileDialog"/>), and every change goes through
/// <see cref="MainWindow.ShowAccount"/>, which rebuilds this page.
/// </para>
/// </remarks>
internal static class ProfilePage
{
    // 880 (was 780): the Steam and speedrun.com chips side by side under the name need the room (the author 2026-12-14)
    const double Column = 880;

    /// <summary>Whose profile the page shows: the logged-in player's own, or another player's (a friend, a player found).</summary>
    sealed record View(AccountRow Account, ProfileRow Profile, Bitmap? Picture, bool Mine);

    public static Control Build(MainWindow w)
    {
        var acc = w.Api.Accounts;
        if (acc.Me is not { } me || acc.MyProfile is not { } mine)
        {
            _viewing = null;
            w.ReleaseWallpaper();
            return Plain(LoggedOut(w));
        }

        // online, a player not heard of yet is asked for: wait for them (not your own page instead)
        if (_viewing is { } wanted && wanted != me.Key && !acc.PasswordLogin && acc.AccountOf(wanted) is null)
            return Plain(Waiting(w, DateTime.UtcNow - _askedAt < TimeSpan.FromSeconds(15)));

        var achv = ReadAchievements(w);
        View v;
        // ⚠ a player who blocked you can't be looked at (the search and friends lists leave them out too)
        if (_viewing is { } key && key != me.Key && acc.AccountOf(key) is { } them && acc.ProfileOf(key) is { } tp && !acc.HasBlocked(key, me.Key))
        {
            v = new View(them, tp, FriendsPanel.Picture(acc, tp), false);
            achv = Theirs(acc, tp, achv);
        }
        else
        {
            _viewing = null;
            var pic = acc.PictureFile(mine) is { } f ? ProfileDialog.Load(f) : null;
            if (_preview is { } pv)
            {
                mine = mine with { Banner = pv.Banner };
                if (pv.Picture is not null) pic = ProfileDialog.Load(pv.Picture);
                else if (pv.DropPicture) pic = null;
            }
            v = new View(me, mine, pic, true);
        }
        var p = v.Profile;
        // the window's own wallpaper behind everything becomes the banner too, and stops changing while this tab shows
        w.HoldWallpaper(p.Banner is { Length: > 0 } hb && LoadBanner(hb) is { } held ? held : v.Picture, LetterColours(p.Display));

        var column = new StackPanel { MaxWidth = Column, Margin = new Thickness(24, v.Mine ? 110 : 72, 24, 28) };
        if (!v.Mine || AdminPage.Opened == me.Key) column.Children.Add(BackLink(w));
        column.Children.Add(Header(w, v, achv));
        column.Children.Add(Body(w, v, achv));

        var page = new Panel();
        page.Children.Add(Backdrop(p, v.Picture));
        page.Children.Add(Panels.Scroll(column));
        if (_preview is not null && v.Mine) page.Children.Add(PreviewTag());
        return Plain(page);
    }

    // ── another player's profile (the author 2026-12-13: "add friends and browse their profile") ──
    static string? _viewing;

    /// <summary>Open a player's profile on the PROFILE tab (your own, when it is you).</summary>
    internal static void Show(MainWindow w, string key)
    {
        // (from the admins' list, and back again from this player's inventory: the way back is the list)
        if (AdminPage.Opened != key) AdminPage.Opened = null;
        _preview = null;
        _viewing = w.Api.Accounts.Me?.Key == key ? null : key;
        _askedAt = DateTime.UtcNow;
        w.ShowTab(Array.IndexOf(MainWindow.TabNames, "PROFILE"));
    }

    static DateTime _askedAt;

    /// <summary>
    /// Online: the player's profile is on its way (it shows by itself when it arrives). After 15 seconds without it: they
    /// can't be shown (gone, or they blocked you; the server doesn't say which).
    /// </summary>
    static Control Waiting(MainWindow w, bool stillAsking)
    {
        if (stillAsking) Avalonia.Threading.DispatcherTimer.RunOnce(() => w.RefreshIf("PROFILE"), TimeSpan.FromSeconds(16));
        var back = Button("← Back to my profile", () => { Mine(); w.RefreshIf("PROFILE"); });
        back.HorizontalAlignment = HorizontalAlignment.Center;
        return new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10,
            Margin = new Thickness(24),
            Children =
            {
                new TextBlock
                {
                    Text = stillAsking ? "Getting their profile…" : "This player can't be shown.",
                    FontSize = 18, FontWeight = FontWeight.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                },
                new TextBlock
                {
                    Text = stillAsking ? "It shows here as soon as the accounts server answers." : "Their account may be gone, or the accounts server can't be reached.",
                    FontSize = 13, Foreground = Brush.Parse("#8CFFFFFF"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 380,
                },
                back,
            },
        };
    }

    /// <summary>The page shows your own profile again (the PROFILE tab was clicked, or another tab was).</summary>
    internal static void Mine() => _viewing = null;

    /// <summary>The account whose profile is showing, when it isn't your own (for tests and the friends list).</summary>
    internal static string? Viewing => _viewing;

    static Control BackLink(MainWindow w)
    {
        bool admin = AdminPage.Opened is { } o && o == (_viewing ?? w.Api.Accounts.Me?.Key) && w.Api.Accounts.AmAdmin;
        var b = new Button
        {
            Content = admin ? "←  Back to the player list" : "←  Back to my profile",
            FontSize = 13,
            Foreground = Brush.Parse("#E6FFFFFF"),
            Background = Brush.Parse("#B3101317"),
            BorderBrush = Brush.Parse("#26FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 5),
            Margin = new Thickness(0, 0, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        b.Click += (_, _) => { if (admin) AdminPage.Back(w); else { Mine(); w.RefreshTab(); } };
        return b;
    }

    /// <summary>What another player's profile shows of their achievements: what their own profile last saw, with the game's icons.</summary>
    static Achv Theirs(IAccounts acc, ProfileRow p, Achv all)
    {
        if (acc.ShowcaseOf(p.Key) is not { } s || s.Total == 0)
            return new Achv(0, 0, [], [], p.Display + " hasn't shown any achievements yet.");
        var shown = s.Shown.Select(n => all.All.FirstOrDefault(x => x["name"]?.ToString() == n)).OfType<JsonObject>().ToList();
        return new Achv(s.Earned, s.Total, shown, all.All, "");
    }

    /// <summary>
    /// Keep what friends see of the logged-in player's achievements (read from this PC's save; only written when it changed).
    /// </summary>
    internal static void KeepShowcase(MainWindow w)
    {
        try
        {
            var (list, _, _, _, _) = Achievements.Read(null);
            var real = list.Where(x => x.Enum != "ePLATINUM").ToList();
            if (real.Count == 0) return;
            var shown = real.Where(x => x.Earned).OrderBy(x => TierOrder(x.Tier)).Take(14).Select(x => x.Enum).ToList();
            w.Api.Accounts.KeepShowcase(real.Count(x => x.Earned), real.Count, shown);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    static int TierOrder(string? tier) => (tier ?? "").ToLowerInvariant() switch { "gold" => 0, "silver" => 1, "bronze" => 2, _ => 3 };

    // ── before Save: the Profile box shows its banner and picture here ──
    static (string Banner, byte[]? Picture, bool DropPicture)? _preview;

    /// <summary>Show the profile page with the banner and picture picked in the Profile box, not saved yet.</summary>
    internal static void ShowPreview(MainWindow w, string banner, byte[]? picture, bool dropPicture)
    {
        _preview = (banner, picture, dropPicture);
        _viewing = null;
        w.ShowTab(Array.IndexOf(MainWindow.TabNames, "PROFILE"));
    }

    /// <summary>Back to the saved profile (the box was closed, or saved).</summary>
    internal static void EndPreview(MainWindow w, bool refresh = true)
    {
        if (_preview is null) return;
        _preview = null;
        if (refresh) w.RefreshIf("PROFILE");
    }

    static Control PreviewTag() => new Border
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(14),
        Padding = new Thickness(12, 5),
        CornerRadius = new CornerRadius(12),
        Background = Brush.Parse("#CC101317"),
        BorderBrush = Brush.Parse("#8BD968"),
        BorderThickness = new Thickness(1),
        Child = new TextBlock { Text = "Preview: press Save to keep it", FontSize = 12.5, Foreground = Brush.Parse("#8BD968") },
    };

    /// <summary>
    /// The panel without the strip the other tabs have at the top (the author 2026-12-13: no bar with "PROFILE" and "Profile settings";
    /// Edit Profile is on the page, and its box has the settings).
    /// </summary>
    static Border Plain(Control child)
    {
        var card = new Border { Child = child };
        card.Classes.Add("panel");
        return card;
    }

    // ── the top panel: picture, name, speedrun.com, country, About; achievements and Edit Profile on the right ──
    static Control Header(MainWindow w, View v, Achv a)
    {
        var p = v.Profile;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };

        // the picture in a thin frame, square like Steam's
        var frame = new Border
        {
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Top,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#8BD968"), 0), new GradientStop(Color.Parse("#276B0D"), 1) },
            },
            Child = ProfileDialog.Avatar(v.Picture, p.Display, 150, round: false),
        };
        grid.Children.Add(frame);

        // the name, and under it the Steam and speedrun.com links on one line (the author 2026-12-14: "the steam link should be on the
        // same line as the speedrun.com link and it should display under the display name")
        var nameLine = new SelectableTextBlock
        {
            Text = p.Display,
            FontSize = 26,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
        };
        var links = new ChipLine { Margin = new Thickness(0, 6, 0, 0) };
        if (p.Steam is { } st) links.Children.Add(SteamChip(w, st));
        if (p.Speedrun is { } sr) links.Children.Add(SpeedrunChip(w, sr));

        var under = new List<string>();
        if (Profiles.CountryName(p.Country) is { Length: > 0 } country) under.Add(country);
        under.Add("@" + v.Account.Name);
        if (w.Api.Accounts.IsAdmin(v.Account.Key)) under.Add("Admin");
        if (w.Api.Accounts.IsBanned(v.Account.Key)) under.Add("Banned");     // (only admins see banned players at all)

        var text = new StackPanel
        {
            Margin = new Thickness(20, 2, 16, 0),
            Children =
            {
                nameLine,
                links,
                new TextBlock { Text = string.Join("   ·   ", under), FontSize = 13, Foreground = Brush.Parse("#A6FFFFFF"), Margin = new Thickness(0, links.Children.Count > 0 ? 9 : 4, 0, 0) },
                p.About.Length > 0
                    ? new SelectableTextBlock { Text = p.About, FontSize = 13.5, LineHeight = 20, Foreground = Brush.Parse("#E6FFFFFF"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) }
                    : new TextBlock { Text = "No information given.", FontSize = 13.5, FontStyle = FontStyle.Italic, Foreground = Brush.Parse("#73FFFFFF"), Margin = new Thickness(0, 14, 0, 0) },
            },
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        // on the right, where Steam has the level: the achievements, and Edit Profile
        var ring = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(23),
            BorderThickness = new Thickness(3),
            BorderBrush = Brush.Parse(a.Total > 0 && a.Earned == a.Total ? "#8EC5E4" : "#E3BB43"),
            Child = new TextBlock { Text = a.Total > 0 ? a.Earned.ToString(CultureInfo.InvariantCulture) : "–", FontSize = 17, FontWeight = FontWeight.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var level = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children =
            {
                new TextBlock { Text = "Achievements", FontSize = 17, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center },
                ring,
            },
        };
        Control action;
        if (v.Mine) action = Button("Edit Profile", async () => await new ProfileDialog(w).ShowDialog(w));
        else action = RelationButtons(w, v);
        action.HorizontalAlignment = HorizontalAlignment.Right;
        action.Margin = new Thickness(0, 14, 0, 0);
        var right = new StackPanel { Width = 190, Children = { level, action } };
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        return new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#D9101317"), 0), new GradientStop(Color.Parse("#99101317"), 1) },
            },
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Padding = new Thickness(22, 22, 22, 22),
            Child = grid,
        };
    }

    /// <summary>The linked Steam account as a chip under the name (Steam's blue; no logo, just the word).</summary>
    static Control SteamChip(MainWindow w, SteamUser st) =>
        // ⚠ the address is made from the 17-digit id, never taken from anywhere else
        Chip(w, "Steam", st.Shown, "#9CD4F7", "#33171A21", "#6666C0F4", "Open " + st.Shown + "'s Steam profile", "https://steamcommunity.com/profiles/" + st.Id);

    /// <summary>The speedrun.com account as a chip under the name, beside the Steam one.</summary>
    static Control SpeedrunChip(MainWindow w, SpeedrunUser sr) =>
        Chip(w, "speedrun.com", sr.Name, "#8BD968", "#262E7D12", "#663A8A1A", "Open " + sr.Name + "'s speedrun.com page", sr.Link);

    /// <summary>
    /// The chips under the name, always on ONE line (the author 2026-12-14): each gets its full width when they fit; when they don't,
    /// the longer one gives up room first, then both alike, and the name inside ends in "…" (the chip's name fills its middle).
    /// </summary>
    /// <remarks>
    /// ⚠ NOTHING IS CHANGED DURING LAYOUT (no MaxWidth set on a child), only how wide each chip is measured: changing a child
    /// here would ask for another layout pass, and another. Measuring the names' text beforehand was tried and was wrong by a
    /// few pixels (a detached TextBlock doesn't get the same font as one in the window).
    /// </remarks>
    sealed class ChipLine : Panel
    {
        const double Gap = 8;
        double[] _given = [];

        protected override Size MeasureOverride(Size available)
        {
            var kids = Children.ToList();
            var natural = new double[kids.Count];
            double height = 0;
            for (int i = 0; i < kids.Count; i++)
            {
                kids[i].Measure(Size.Infinity);
                natural[i] = kids[i].DesiredSize.Width;
                height = Math.Max(height, kids[i].DesiredSize.Height);
            }
            _given = Share(natural, available.Width - Gap * Math.Max(0, kids.Count - 1));
            for (int i = 0; i < kids.Count; i++)
                if (_given[i] < natural[i]) kids[i].Measure(new Size(_given[i], double.PositiveInfinity));
            double total = _given.Sum() + Gap * Math.Max(0, kids.Count - 1);
            return new Size(Math.Max(0, total), height);
        }

        protected override Size ArrangeOverride(Size final)
        {
            double x = 0;
            var kids = Children.ToList();
            for (int i = 0; i < kids.Count && i < _given.Length; i++)
            {
                kids[i].Arrange(new Rect(x, 0, _given[i], kids[i].DesiredSize.Height));
                x += _given[i] + Gap;
            }
            return final;
        }

        /// <summary>The widths when <paramref name="room"/> is all there is: cut the widest down first, until all fit.</summary>
        static double[] Share(double[] want, double room)
        {
            var got = (double[])want.Clone();
            if (double.IsInfinity(room) || got.Sum() <= room) return got;
            // lower a common ceiling until the total fits: the wide ones meet it, the narrow ones keep their width
            double lo = 0, hi = got.Max();
            for (int step = 0; step < 40; step++)
            {
                double mid = (lo + hi) / 2;
                if (want.Sum(x => Math.Min(x, mid)) > room) hi = mid; else lo = mid;
            }
            for (int i = 0; i < got.Length; i++) got[i] = Math.Floor(Math.Min(want[i], lo));
            return got;
        }
    }

    /// <summary>A link chip: the site in bold, the name, ↗. The name fills the middle, so a narrower chip ends it in "…".</summary>
    static Control Chip(MainWindow w, string site, string name, string ink, string fill, string edge, string tip, string url)
    {
        var siteText = new TextBlock { Text = site, FontSize = 11.5, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
        var arrow = new TextBlock { Text = "↗", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
        DockPanel.SetDock(siteText, Dock.Left);
        DockPanel.SetDock(arrow, Dock.Right);
        var b = new Button
        {
            Content = new DockPanel
            {
                Children =
                {
                    siteText,
                    arrow,
                    new TextBlock { Text = name, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                },
            },
            Background = Brush.Parse(fill),
            BorderBrush = Brush.Parse(edge),
            BorderThickness = new Thickness(1),
            Foreground = Brush.Parse(ink),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 3),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => w.Api.open_url(url);
        return b;
    }

    // ── the lower panel: the achievement showcase on the left, a side column on the right ──
    static Control Body(MainWindow w, View v, Achv a)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,24,200") };
        grid.Children.Add(new StackPanel { Spacing = 22, Children = { Showcase(w, a, v.Mine), LikedShowcase(w, v) } });
        var side = Side(w, v, a);
        Grid.SetColumn(side, 2);
        grid.Children.Add(side);
        return new Border
        {
            Background = Brush.Parse("#E6101317"),
            CornerRadius = new CornerRadius(0, 0, 6, 6),
            Padding = new Thickness(22, 20),
            Child = grid,
        };
    }

    static Control Showcase(MainWindow w, Achv a, bool mine)
    {
        var box = new StackPanel();
        box.Children.Add(Title("Achievement Showcase"));
        var inner = new StackPanel { Spacing = 12 };
        if (a.Total == 0)
            inner.Children.Add(Faint(a.Note.Length > 0 ? a.Note : "No save file found yet. Play the game once."));
        else
        {
            int pct = (int)Math.Round(a.Earned * 100.0 / a.Total);
            inner.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 30,
                Children = { BigNumber(a.Earned.ToString(CultureInfo.InvariantCulture), "Achievements"), BigNumber(pct + "%", "Completed") },
            });
            var badges = new WrapPanel();
            foreach (var it in a.Shown) badges.Children.Add(Badge(it));
            if (badges.Children.Count > 0) inner.Children.Add(badges);
            else inner.Children.Add(Faint("None earned yet."));
            inner.Children.Add(Meter(pct));
        }
        if (mine)
        {
            var all = Panels.Link("See all achievements", () => w.ShowTab(Array.IndexOf(MainWindow.TabNames, "ACHIEVEMENTS")));
            all.HorizontalAlignment = HorizontalAlignment.Left;
            inner.Children.Add(all);
        }
        box.Children.Add(new Border { Background = Brush.Parse("#0DFFFFFF"), CornerRadius = new CornerRadius(4), Padding = new Thickness(14), Child = inner });
        return box;
    }

    /// <summary>The mods the player liked in Browse, newest first, with their pictures; a click opens the mod's page.</summary>
    static Control LikedShowcase(MainWindow w, View v)
    {
        var likes = w.Api.Accounts.LikesOf(v.Account.Key);
        var box = new StackPanel();
        box.Children.Add(Title("Liked Mods"));
        var inner = new StackPanel { Spacing = 8 };
        if (likes.Count == 0)
            inner.Children.Add(Faint(v.Mine ? "No liked mods yet. Press ♡ Like on a mod in Browse and it shows here." : v.Profile.Display + " hasn't liked any mods yet."));
        else
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,10,*") };
            int i = 0;
            foreach (var l in likes.Take(6))
            {
                var row = LikedRow(w, l);
                Grid.SetColumn(row, i % 2 * 2);
                Grid.SetRow(row, i / 2);
                if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                grid.Children.Add(row);
                i++;
            }
            inner.Children.Add(grid);
        }
        if (v.Mine)
        {
            var all = Panels.Link(likes.Count > 6 ? $"See all {likes.Count} liked mods" : "See liked mods in Browse", () => Panels.ShowLiked(w));
            all.HorizontalAlignment = HorizontalAlignment.Left;
            inner.Children.Add(all);
        }
        else if (likes.Count > 6) inner.Children.Add(Faint($"and {likes.Count - 6} more"));
        box.Children.Add(new Border { Background = Brush.Parse("#0DFFFFFF"), CornerRadius = new CornerRadius(4), Padding = new Thickness(14), Child = inner });
        return box;
    }

    static Control LikedRow(MainWindow w, LikeRow l)
    {
        var tile = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(4),
            Background = Brush.Parse("#14FFFFFF"),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 10, 0),
        };
        if (l.Thumb.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) _ = Panels.FillThumb(tile, l.Thumb);
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        g.Children.Add(tile);
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = l.Name.Length > 0 ? l.Name : "(no name)", FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = string.Join("   ", new[] { l.Author.Length > 0 ? "by " + l.Author : "", l.Category }.Where(x => x.Length > 0)), FontSize = 11.5, Foreground = Brush.Parse("#8CFFFFFF"), TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        var b = new Button
        {
            Content = g,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4),
            Margin = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        ToolTip.SetTip(b, "Open " + l.Name + " on GameBanana");
        // ⚠ the address came from GameBanana's feed and was kept: only ever open a GameBanana page
        b.Click += (_, _) => { if (l.Url.StartsWith("https://gamebanana.com/", StringComparison.OrdinalIgnoreCase)) w.Api.open_url(l.Url); };
        return b;
    }

    static Control Side(MainWindow w, View v, Achv a)
    {
        var acc = w.Api.Accounts;
        var state = acc.PresenceOf(v.Account.Key, Playing());
        var side = new StackPanel { Spacing = 2 };
        side.Children.Add(new TextBlock
        {
            // (online, only friends are told whether a player is here)
            Text = state.Hidden ? "Friends see when they're online" : state.Online ? state.Playing ? "Currently playing" : "Currently in the launcher" : "Currently offline",
            FontSize = state.Hidden ? 13 : 16,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse(state.Hidden ? "#80FFFFFF" : state.Online ? state.Playing ? "#8BD968" : "#7FB7DA" : "#99FFFFFF"),
            Margin = new Thickness(0, 0, 0, 2),
        });
        if (state.Online && state.Playing) side.Children.Add(new TextBlock { Text = "Mini Ninjas", FontSize = 13, Foreground = Brush.Parse("#8BD968") });
        else if (!state.Online && state.LastSeen is { } seen) side.Children.Add(new TextBlock { Text = "Last online " + FriendsPanel.Ago(seen), FontSize = 12.5, Foreground = Brush.Parse("#80FFFFFF") });
        side.Children.Add(new Border { Height = 14 });

        int liked = acc.LikesOf(v.Account.Key).Count;
        string earned = a.Total > 0 ? a.Earned.ToString(CultureInfo.InvariantCulture) : "";
        // (the multiplayer items they own)
        string items = acc.ItemsOf(v.Account.Key).Count.ToString(CultureInfo.InvariantCulture);
        if (v.Mine)
        {
            side.Children.Add(SideLink("Achievements", earned, () => w.ShowTab(Array.IndexOf(MainWindow.TabNames, "ACHIEVEMENTS"))));
            side.Children.Add(SideLink("Inventory", items, () => Inventory.ShowOf(w, v.Account.Key)));
            side.Children.Add(SideLink("Liked", liked.ToString(CultureInfo.InvariantCulture), () => Panels.ShowLiked(w)));
        }
        else
        {
            side.Children.Add(SideLink("Achievements", earned, null));
            side.Children.Add(SideLink("Inventory", items, () => Inventory.ShowOf(w, v.Account.Key)));
            side.Children.Add(SideLink("Liked", liked.ToString(CultureInfo.InvariantCulture), null));
        }
        side.Children.Add(new Border { Height = 14 });
        side.Children.Add(FriendsBox(w, v));
        side.Children.Add(new Border { Height = 14 });
        side.Children.Add(new TextBlock { Text = "Joined", FontSize = 12, Foreground = Brush.Parse("#73FFFFFF") });
        side.Children.Add(new TextBlock { Text = v.Account.Made.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.InvariantCulture), FontSize = 13.5, Foreground = Brush.Parse("#D9FFFFFF") });
        return side;
    }

    /// <summary>
    /// Friends, like Steam's side column: the count (yours opens the friends list) and up to six of them, a click opens theirs.
    /// </summary>
    static Control FriendsBox(MainWindow w, View v)
    {
        var acc = w.Api.Accounts;
        var me = acc.Me!.Key;
        bool playing = Playing();
        // ⚠ never someone who blocked the one looking
        var keys = acc.FriendsOf(v.Account.Key).Where(k => k == me || !acc.HasBlocked(k, me)).ToList();
        var box = new StackPanel { Spacing = 2 };
        box.Children.Add(SideLink("Friends", keys.Count.ToString(CultureInfo.InvariantCulture), v.Mine ? () => FriendsPanel.Open(w) : null));
        var shown = keys
            .Select(k => (Key: k, Profile: acc.ProfileOf(k), State: acc.PresenceOf(k, playing)))
            .Where(x => x.Profile is not null)
            .OrderByDescending(x => x.State.Online).ThenByDescending(x => x.State.LastSeen)
            .Take(6);
        foreach (var x in shown)
        {
            var p = x.Profile!;
            string ink = x.State.Online ? x.State.Playing ? "#8BD968" : "#7FB7DA" : "#CCFFFFFF";
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            g.Children.Add(ProfileDialog.Avatar(FriendsPanel.Picture(acc, p), p.Display, 26, round: false));
            var name = new TextBlock
            {
                Text = x.Key == me ? p.Display + " (you)" : p.Display,
                FontSize = 13,
                Foreground = Brush.Parse(ink),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(name, 1);
            g.Children.Add(name);
            var b = new Button
            {
                Content = g,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            };
            ToolTip.SetTip(b, FriendsPanel.Status(x.State));
            string key = x.Key;
            b.Click += (_, _) => Show(w, key);
            box.Children.Add(b);
        }
        if (keys.Count == 0)
            box.Children.Add(new TextBlock
            {
                Text = v.Mine ? "Add friends from the Friends list." : "No friends yet.",
                FontSize = 12,
                Foreground = Brush.Parse("#73FFFFFF"),
                TextWrapping = TextWrapping.Wrap,
            });
        return box;
    }

    /// <summary>On another player's profile, where Edit Profile is on yours: Add Friend, Accept, ✓ Friends ▾, Unblock…</summary>
    static Control RelationButtons(MainWindow w, View v)
    {
        var acc = w.Api.Accounts;
        var p = v.Profile;
        string key = p.Key;
        void Done(string said) { w.SetStatus(said); w.FriendsChanged(); }
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        switch (acc.RelationTo(key))
        {
            case Relation.Friends:
            {
                var b = Button("✓ Friends  ▾", () => { });
                b.Flyout = FriendsPanel.FriendMenu(w, key, p, withProfile: false);
                ToolTip.SetTip(b, "Remove or block");
                row.Children.Add(b);
                break;
            }
            case Relation.Sent:
            {
                var b = Button("Request sent  ▾", () => { });
                var menu = new MenuFlyout();
                var cancel = new MenuItem { Header = "Take the request back" };
                cancel.Click += (_, _) => { acc.RemoveFriend(key); Done("Request to " + p.Display + " taken back."); };
                menu.Items.Add(cancel);
                menu.Items.Add(BlockItem(w, key, p));
                b.Flyout = menu;
                row.Children.Add(b);
                break;
            }
            case Relation.Received:
                row.Children.Add(Button("Accept", () => { acc.Accept(key); Done($"You and {p.Display} are friends now."); }, green: true));
                row.Children.Add(Button("Decline", () => { acc.RemoveFriend(key); Done("Request from " + p.Display + " declined."); }));
                break;
            case Relation.Blocked:
                row.Children.Add(Button("Unblock", () => { acc.Unblock(key); Done(p.Display + " is not blocked any more."); }));
                break;
            default:
            {
                row.Children.Add(Button("Add Friend", () => FriendsPanel.Ask(w, p), green: true));
                var more = Button("⋯", () => { });
                more.Padding = new Thickness(10, 7);
                var menu = new MenuFlyout();
                menu.Items.Add(BlockItem(w, key, p));
                more.Flyout = menu;
                row.Children.Add(more);
                break;
            }
        }
        // an admin can make them one too (or stop them being one)
        if (acc.AmAdmin)
        {
            var menu = row.Children.OfType<Button>().LastOrDefault(b => b.Flyout is MenuFlyout)?.Flyout as MenuFlyout;
            if (menu is null)
            {
                var more = Button("⋯", () => { });
                more.Padding = new Thickness(10, 7);
                more.Flyout = menu = new MenuFlyout();
                row.Children.Add(more);
            }
            else menu.Items.Add(new Separator());
            bool banned = acc.IsBanned(key);
            if (!banned) menu.Items.Add(AdminItem(w, key, p));
            if (!acc.IsAdmin(key)) menu.Items.Add(BanItem(w, key, p, banned));    // (an admin can't be banned: remove admin first)
        }
        return row;
    }

    /// <summary>Ban or unban (admins; the author 2026-12-14: "we need a ban button that bans a user"). Asks first.</summary>
    static MenuItem BanItem(MainWindow w, string key, ProfileRow p, bool banned)
    {
        var item = new MenuItem { Header = banned ? "Unban" : "Ban…" };
        ToolTip.SetTip(item, banned ? "They can sign in and be found again" : "They can't sign in or be found any more");
        item.Click += async (_, _) =>
        {
            if (!banned && !await ConfirmDialog.Ask(w, $"Are you sure you want to ban {p.Display}?",
                    "They are logged out and can't sign in again. Nobody but admins can find them, see their profile or their items. "
                    + "Their account and items are kept, so unbanning gives everything back.", "Ban")) return;
            var bad = await Task.Run(() => banned ? w.Api.Accounts.Unban(key) : w.Api.Accounts.Ban(key));
            w.SetStatus(bad ?? (banned ? $"{p.Display} is not banned any more." : $"{p.Display} is banned."));
            w.FriendsChanged();
            w.RefreshTab();
        };
        return item;
    }

    static MenuItem AdminItem(MainWindow w, string key, ProfileRow p)
    {
        bool admin = w.Api.Accounts.IsAdmin(key);
        var item = new MenuItem { Header = admin ? "Remove admin" : "Make admin" };
        ToolTip.SetTip(item, admin ? "They can't give items any more" : "They can give and take items, and make other admins");
        item.Click += (_, _) =>
        {
            var bad = admin ? w.Api.Accounts.RemoveAdmin(key) : w.Api.Accounts.MakeAdmin(key);
            w.SetStatus(bad ?? (admin ? $"{p.Display} is not an admin any more." : $"{p.Display} is an admin now."));
            w.RefreshTab();
        };
        return item;
    }

    static MenuItem BlockItem(MainWindow w, string key, ProfileRow p)
    {
        var block = new MenuItem { Header = "Block" };
        block.Click += async (_, _) =>
        {
            if (!await ConfirmDialog.Block(w, p.Display)) return;     // (asked first, the author 2026-12-14)
            w.Api.Accounts.Block(key); w.SetStatus("You blocked " + p.Display + "."); w.FriendsChanged();
        };
        return block;
    }

    /// <summary>Whether a Mini Ninjas is running (only its name is looked at).</summary>
    internal static bool Playing()
    {
        try
        {
            var ps = Process.GetProcessesByName("ninja");
            foreach (var x in ps) x.Dispose();
            return ps.Length > 0;
        }
        catch { return false; }
    }

    // ── the achievements, from the same reading the ACHIEVEMENTS tab uses ──
    /// <param name="All">Every achievement of the game (for the icons of another player's).</param>
    sealed record Achv(int Earned, int Total, List<JsonObject> Shown, List<JsonObject> All, string Note);

    static Achv ReadAchievements(MainWindow w)
    {
        try
        {
            var r = JsonSerializer.SerializeToNode(w.Api.achievements(-1)) as JsonObject;
            // ⚠ the platinum is not one of the ones you collect (the tab leaves it out of the count too)
            var real = (r?["items"]?.AsArray() ?? []).OfType<JsonObject>().Where(x => x["name"]?.ToString() != "ePLATINUM").ToList();
            var earned = real.Where(Earned).ToList();
            // gold first, then silver, then bronze: the showcase shows the best ones
            var shown = earned.OrderBy(x => TierOrder(x["Tier"]?.ToString())).Take(14).ToList();
            return new Achv(earned.Count, real.Count, shown, real, r?["note"]?.ToString() ?? "");
        }
        catch (Exception e) { return new Achv(0, 0, [], [], "The achievements could not be read: " + e.Message); }
    }

    static bool Earned(JsonObject x) => x["Earned"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    static Control Badge(JsonObject it)
    {
        var tier = it["Tier"]?.ToString() ?? "";
        Control c = it["icon"]?.ToString() is { Length: > 0 } icon && MainWindow.Decode(icon) is { } bmp
            ? new Image { Source = bmp, Width = 48, Height = 48 }
            : new Border
            {
                Width = 48,
                Height = 48,
                CornerRadius = new CornerRadius(6),
                Background = Brush.Parse("#14FFFFFF"),
                BorderBrush = Brush.Parse(Panels.TierInk(tier)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = it["Glyph"]?.ToString() is { Length: > 0 and <= 2 } g ? g : "★",     // some glyphs are icon NAMES ("boss")
                    FontSize = 20,
                    Foreground = Brush.Parse(Panels.TierInk(tier)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
        c.Margin = new Thickness(0, 0, 6, 6);
        ToolTip.SetTip(c, (it["Title"]?.ToString() ?? "") + (it["Desc"]?.ToString() is { Length: > 0 } d ? "\n" + d : ""));
        return c;
    }

    static Control Meter(int pct)
    {
        var fill = new Border { Height = 5, CornerRadius = new CornerRadius(3), Background = Brush.Parse("#E3BB43"), HorizontalAlignment = HorizontalAlignment.Left };
        var meter = new Border { Height = 5, CornerRadius = new CornerRadius(3), Background = Brush.Parse("#14FFFFFF"), ClipToBounds = true, Child = fill };
        meter.SizeChanged += (_, e) => fill.Width = Math.Max(0, e.NewSize.Width * pct / 100.0);
        return meter;
    }

    // ── the banner behind everything ──
    /// <summary>
    /// The chosen wallpaper over the whole tab, darker towards the bottom; without one, the profile picture blurred, and without
    /// that the colour of the name's letter.
    /// </summary>
    static Control Backdrop(ProfileRow p, Bitmap? pic)
    {
        var layers = new Panel { ClipToBounds = true };
        if (p.Banner is { Length: > 0 } b && LoadBanner(b) is { } banner)
            layers.Children.Add(new Image { Source = banner, Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top });
        else if (pic is not null)
            layers.Children.Add(new Image { Source = pic, Stretch = Stretch.UniformToFill, Effect = new BlurEffect { Radius = 60 }, Opacity = 0.85 });
        else
            layers.Children.Add(new Border { Background = LetterColours(p.Display) });
        layers.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#00000000"), 0), new GradientStop(Color.Parse("#99000000"), 1) },
            },
        });
        return layers;
    }

    /// <summary>The colour of the name's letter, light to dark: the banner of a profile with no picture.</summary>
    static IBrush LetterColours(string name)
    {
        var colour = ((ProfileDialog.Avatar(null, name, 10) as Border)?.Background as ISolidColorBrush)?.Color ?? Color.Parse("#3E7A2A");
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(colour, 0), new GradientStop(Color.FromArgb(255, (byte)(colour.R / 4), (byte)(colour.G / 4), (byte)(colour.B / 4)), 1) },
        };
    }

    // the page is rebuilt on every change; a 2000-pixel wallpaper is read once
    static readonly Dictionary<string, (DateTime When, Bitmap Picture)> _banners = [];

    static Bitmap? LoadBanner(string name)
    {
        var f = ProfileDialog.BannerFiles().FirstOrDefault(x => string.Equals(Path.GetFileName(x), name, StringComparison.OrdinalIgnoreCase));
        if (f is null) return null;
        try
        {
            var when = File.GetLastWriteTimeUtc(f);
            if (_banners.TryGetValue(f, out var c) && c.When == when) return c.Picture;
            using var s = File.OpenRead(f);
            var bmp = Bitmap.DecodeToWidth(s, 1920);
            _banners[f] = (when, bmp);
            return bmp;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // ── nobody logged in ──
    static Control LoggedOut(MainWindow w)
    {
        var login = Button("Log in", async () => await new LoginDialog(w).ShowDialog(w), green: true);
        login.HorizontalAlignment = HorizontalAlignment.Center;
        return new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10,
            Margin = new Thickness(24),
            Children =
            {
                new Border
                {
                    Width = 96, Height = 96, CornerRadius = new CornerRadius(6), Background = Brush.Parse("#14FFFFFF"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new TextBlock { Text = "?", FontSize = 44, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#59FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                },
                new TextBlock { Text = "You're not logged in", FontSize = 20, FontWeight = FontWeight.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = "Log in, or make an account, to have a profile with a picture, a name, your country and a few words about you.", FontSize = 13, Foreground = Brush.Parse("#8CFFFFFF"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 380 },
                login,
            },
        };
    }

    // ── looks ──
    static TextBlock Title(string text) => new()
    {
        Text = text,
        FontSize = 17,
        Foreground = Brushes.White,
        Margin = new Thickness(0, 0, 0, 10),
    };

    static Control BigNumber(string number, string label) => new StackPanel
    {
        Children =
        {
            new TextBlock { Text = number, FontSize = 26, FontWeight = FontWeight.Bold, Foreground = Brushes.White },
            new TextBlock { Text = label, FontSize = 12, Foreground = Brush.Parse("#8CFFFFFF") },
        },
    };

    static Control SideLink(string label, string count, Action? click)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        g.Children.Add(new TextBlock { Text = label, FontSize = 15, Foreground = Brush.Parse("#D9FFFFFF") });
        var n = new TextBlock { Text = count, FontSize = 15, Foreground = Brush.Parse("#8CFFFFFF") };
        Grid.SetColumn(n, 1);
        g.Children.Add(n);
        var b = new Button
        {
            Content = g,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        if (click is null)
        {
            // another player's numbers: shown, nothing to open
            b.IsHitTestVisible = false;
            b.Cursor = null;
        }
        else b.Click += (_, _) => click();
        return b;
    }

    static TextBlock Faint(string text) => new()
    {
        Text = text,
        FontSize = 13,
        Foreground = Brush.Parse("#73FFFFFF"),
        TextWrapping = TextWrapping.Wrap,
    };

    static Button Button(string text, Action click, bool green = false)
    {
        var b = new Button
        {
            Content = text,
            Background = Brush.Parse(green ? "#276B0D" : "#33FFFFFF"),
            Foreground = Brushes.White,
            FontWeight = green ? FontWeight.Bold : FontWeight.Normal,
            FontSize = 13.5,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(16, 7),
            BorderThickness = new Thickness(0),
        };
        b.Click += (_, _) => click();
        return b;
    }
}
