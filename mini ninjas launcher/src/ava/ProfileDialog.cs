using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using MiniNinjas.Launcher;

namespace MiniNinjas.Ava;

/// <summary>
/// The player's profile (picture, display name, country, a few words) and its settings (speedrun.com).
/// </summary>
/// <remarks>
/// ⚠ THE PROFILE IS KEPT ONLY ON SAVE, like the Settings box: a picture picked and then Cancelled is gone.
/// The speedrun.com connection is kept at once instead: Connect is an action, not part of a form.
/// <para>
/// ⚠ THE PICTURE IS MADE HERE, NOT IN THE BACKEND: Avalonia reads every kind of picture (png, jpg, gif, webp, bmp)
/// and draws it, cut to a square from the middle, at 256x256. The backend only keeps the PNG it is given.
/// </para>
/// </remarks>
internal sealed class ProfileDialog : Window
{
    const int PictureSize = 256;

    readonly MainWindow _owner;
    readonly IAccounts _acc;
    readonly ContentControl _page = new();
    readonly Button _profileTab, _settingsTab;

    // the profile
    readonly TextBox _display = LoginDialog.Box("Display name"), _about = LoginDialog.Box("A few words about you");
    readonly ComboBox _country = new();
    readonly TextBlock _count = new(), _problem = new();
    readonly ContentControl _picture = new();
    readonly Button _removePicture;
    readonly Control _profilePage;
    byte[]? _newPicture;
    bool _dropPicture;
    string _banner = "";
    readonly WrapPanel _banners = new();
    readonly StackPanel _credit = new() { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 2, 0, 0) };
    Dictionary<string, string> _artistLinks = new();

    // the settings
    readonly TextBox _srName = LoginDialog.Box("Paste your API key");
    readonly TextBlock _srProblem = new();
    readonly Button _srConnect = new();
    readonly ContentControl _srState = new();
    readonly StackPanel _srSteps = new() { Margin = new Thickness(0, 10, 0, 0), Spacing = 2 };
    readonly ContentControl _steamState = new();
    readonly TextBlock _steamProblem = new();
    CancellationTokenSource? _steamWait;

    // the welcome: a first Steam sign-in picks the @name and makes the profile (the author 2026-12-14)
    readonly bool _welcome;
    readonly TextBox _handle = LoginDialog.Box("your_name");
    bool _finished;
    readonly Control _settingsPage;

    /// <param name="welcome">
    /// A first Steam sign-in (<see cref="IAccounts.NeedsSetup"/>): the player picks their @name and makes their profile,
    /// their Steam name and picture filled in to change (the author 2026-12-14: "make them create their own @ and display name
    /// and let them choose profile. have their current steam input as the default but let them change it").
    /// ⚠ CLOSED WITHOUT FINISHING = LOGGED OUT, so nobody uses an account without an @name. Signing in again shows it again.
    /// </param>
    public ProfileDialog(MainWindow owner, bool settings = false, bool welcome = false)
    {
        _owner = owner;
        _acc = owner.Api.Accounts;
        _welcome = welcome;
        Title = "Profile";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        Background = Brush.Parse("#14161A");
        FontFamily = new FontFamily("Segoe UI");
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        ShowInTaskbar = false;
        LoginDialog.BoxColours(Resources);

        _profileTab = Tab("Profile", () => Show(false));
        _settingsTab = Tab("Settings", () => Show(true));
        _removePicture = Plain("Remove", () => { _newPicture = null; _dropPicture = true; ShowPicture(); Preview(); });
        _profilePage = ProfilePage();
        _settingsPage = SettingsPage();

        Content = new StackPanel
        {
            Margin = new Thickness(24, 18, 24, 20),
            Children =
            {
                welcome
                    ? new StackPanel
                    {
                        Margin = new Thickness(0, 0, 0, 18),
                        Children =
                        {
                            new TextBlock { Text = "Make your profile", Foreground = Brushes.White, FontSize = 20, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 6) },
                            Words("This is how other players see you. Your Steam name and picture are filled in: change anything you like."),
                        },
                    }
                    : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 18), Children = { _profileTab, _settingsTab } },
                _page,
            },
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        if (welcome) Closed += (_, _) => { if (!_finished) NotFinished(); };
        // closed without Save: the profile page goes back to what is saved
        Closed += (_, _) => MiniNinjas.Ava.ProfilePage.EndPreview(_owner);
        Closed += (_, _) => _steamWait?.Cancel();       // stop waiting for Steam
        Show(settings && !welcome);
        if (welcome) Title = "Welcome";
    }

    /// <summary>The welcome was closed without finishing: logged out (signing in again shows it again).</summary>
    void NotFinished()
    {
        _acc.Logout();
        Inventory.Mine();
        _owner.ShowAccount();
        _owner.RefreshIf("INVENTORY");
        _owner.SetStatus("Sign-in not finished. Sign in again to pick your @name and make your profile.");
    }

    void Show(bool settings)
    {
        _page.Content = settings ? _settingsPage : _profilePage;
        Title = settings ? "Profile settings" : "Profile";
        Dress(_profileTab, !settings);
        Dress(_settingsTab, settings);
    }

    // ── the profile ─────────────────────────────────────────────────────────────────────────
    Control ProfilePage()
    {
        var p = _acc.MyProfile ?? throw new InvalidOperationException("nobody is logged in");

        _display.Text = p.Display;
        _display.MaxLength = Profiles.DisplayMax;

        _country.ItemsSource = new[] { "No country" }.Concat(Profiles.Countries.Select(c => c.Name)).ToList();
        _country.SelectedIndex = Math.Max(0, Array.FindIndex(Profiles.Countries, c => c.Code == p.Country) + 1);
        _country.HorizontalAlignment = HorizontalAlignment.Stretch;
        _country.MaxDropDownHeight = 320;
        _country.FontSize = 14;
        _country.Padding = new Thickness(10, 8);
        _country.Background = Brush.Parse("#0FFFFFFF");
        _country.BorderBrush = Brush.Parse("#26FFFFFF");
        _country.CornerRadius = new CornerRadius(5);
        _country.IsTextSearchEnabled = true;          // typing "ne" jumps to Nepal, Netherlands, ...

        _about.Text = p.About;
        _about.AcceptsReturn = true;
        _about.TextWrapping = TextWrapping.Wrap;
        _about.MaxLength = Profiles.AboutMax;
        _about.Height = 104;
        _about.VerticalContentAlignment = VerticalAlignment.Top;
        _about.Margin = new Thickness(0);
        _count.FontSize = 11.5; _count.Foreground = Brush.Parse("#59FFFFFF"); _count.HorizontalAlignment = HorizontalAlignment.Right;
        void Count() => _count.Text = $"{(_about.Text ?? "").Length} / {Profiles.AboutMax}";
        _about.TextChanged += (_, _) => Count();
        _display.TextChanged += (_, _) => { if (_newPicture is null && !HasPicture()) ShowPicture(); };   // the letter follows the name
        Count();

        Problem(_problem, "");
        ShowPicture();

        var change = Plain("Change picture", async () => await PickPicture());
        var left = new StackPanel
        {
            Width = 128,
            Spacing = 4,
            Children =
            {
                _picture,
                new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), Children = { change, _removePicture } },
            },
        };
        foreach (var b in new[] { change, _removePicture }) b.HorizontalAlignment = HorizontalAlignment.Center;

        var right = new StackPanel
        {
            Children = { Label("Display name"), _display, Label("Country"), _country },
        };
        if (_welcome)
        {
            _handle.Text = _acc.SuggestedHandle;
            _handle.MaxLength = 20;
            _handle.Margin = new Thickness(0, 0, 0, 3);
            _handle.InnerLeftContent = new TextBlock { Text = "@", Foreground = Brush.Parse("#80FFFFFF"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, -6, 0) };
            right.Children.Insert(0, Label("@name"));
            right.Children.Insert(1, _handle);
            right.Children.Insert(2, new TextBlock
            {
                Text = "Only yours: nobody else can have it.\nLetters, numbers, and _ - . (no spaces)",
                Foreground = Brush.Parse("#66FFFFFF"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            });
        }
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 0, 0, 16) };
        top.Children.Add(left);
        right.Margin = new Thickness(20, 0, 0, 0);
        Grid.SetColumn(right, 1);
        top.Children.Add(right);

        var aboutHead = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        aboutHead.Children.Add(Label("About you"));
        Grid.SetColumn(_count, 1);
        aboutHead.Children.Add(_count);

        var save = MakeButton(_welcome ? "Make my profile" : "Save", "#276B0D", true);
        save.IsDefault = true;
        save.Click += async (_, _) => { save.IsEnabled = false; try { await Save(); } finally { save.IsEnabled = true; } };
        var cancel = MakeButton("Cancel", "#12FFFFFF", false);
        cancel.Click += (_, _) => Close();
        if (_welcome) ToolTip.SetTip(cancel, "You are logged out until your profile is made. Sign in again to make it.");

        return new StackPanel
        {
            Children =
            {
                // (the welcome has no Settings page to connect speedrun.com in: that comes after, in Profile settings)
                top, aboutHead, _about, BannerPicker(p), _welcome ? new Control() : SpeedrunLine(p), _problem,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0), Children = { cancel, save } },
            },
        };
    }

    // ── the banner ──────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// The picture behind the profile page: one of the launcher's banners (its <c>banners</c> folder), or Default
    /// (the profile picture, blurred). The author 2026-12-13: "we can have current background as banners"; 2026-12-14: "a seperate
    /// banner folder thats seperate from backgrounds. then the server just tells the launcher whitch one".
    /// </summary>
    Control BannerPicker(ProfileRow p)
    {
        var have = Banners();
        _banner = p.Banner is { Length: > 0 } b && have.Any(x => x.Name == b) ? b : "";
        _banners.Children.Clear();
        _banners.Children.Add(BannerTile("", null));
        foreach (var (name, thumb) in have) _banners.Children.Add(BannerTile(name, thumb));
        _artistLinks = ArtistLinks();
        Mark();
        return new StackPanel { Margin = new Thickness(0, 14, 0, 0), Children = { Label("Banner"), _banners, _credit } };
    }

    /// <summary>
    /// Under the banners, ONLY while a banner with an artist is picked: who made it, with their link. The author 2026-12-14: "on
    /// the banners made by Razkayel ART can you add a credit innside the banner selector? credit Razkayel ART socials:
    /// https://t.me/razkail_art"; then "banner credit is supposed too only show when you click on the banner made by
    /// razkayel art".
    /// </summary>
    /// <remarks>
    /// The artist comes from the file name ("First_Boss by Razkayel ART.jpg"), the link from <c>banners/credits.json</c>
    /// (<c>{"Razkayel ART": "https://t.me/razkail_art"}</c>), so a new picture by the same artist is credited by its name.
    /// </remarks>
    void ShowCredit()
    {
        _credit.Children.Clear();
        var artist = _banner.Length > 0 ? ArtistOf(_banner) : null;
        _credit.IsVisible = artist is not null;
        if (artist is null) return;
        _credit.Children.Add(new TextBlock { Text = "Banner art by " + artist, Foreground = Brush.Parse("#80FFFFFF"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
        if (_artistLinks.TryGetValue(artist, out var link))
            _credit.Children.Add(Plain(ShortLink(link) + "  ↗", () => Api.OpenExternal(link)));
    }

    /// <summary>"by Razkayel ART" at the end of a banner's file name = its artist; null when it doesn't say.</summary>
    internal static string? ArtistOf(string file) => ByArtist(file) is { Success: true } m ? m.Groups[1].Value : null;

    static System.Text.RegularExpressions.Match ByArtist(string file) => System.Text.RegularExpressions.Regex.Match(
        System.IO.Path.GetFileNameWithoutExtension(file), @"(?:^|[\s_])by\s+(.+?)[\s.]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>A banner's tooltip: its name without the "by …" ("First Boss"); the credit shows only once it's picked.</summary>
    static string? BannerTip(string file)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(file);
        if (ByArtist(file) is { Success: true } by) name = name[..by.Index];
        name = name.Replace('_', ' ').Trim(' ', '.', '-');
        return name.Length == 0 ? null : name;
    }

    /// <summary>The artists' links from <c>banners/credits.json</c>; only http(s) links count.</summary>
    static Dictionary<string, string> ArtistLinks()
    {
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var f = System.IO.Path.Combine(Api.AppDir, "banners", "credits.json");
            if (!File.Exists(f)) return links;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == System.Text.Json.JsonValueKind.String && p.Value.GetString() is { } url
                    && Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http"))
                    links[p.Name] = url;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return links;
    }

    static string ShortLink(string url) => System.Text.RegularExpressions.Regex.Replace(url, @"^https?://(www\.)?", "").TrimEnd('/');

    Button BannerTile(string name, Bitmap? thumb)
    {
        var t = new Button
        {
            Tag = name,
            Width = 102,
            Height = 46,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 6, 6),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(2),
            Background = Brush.Parse("#0FFFFFFF"),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = thumb is null
                ? new TextBlock { Text = "Default", FontSize = 12, Foreground = Brush.Parse("#A6FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                : new Image { Source = thumb, Stretch = Stretch.UniformToFill },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        ToolTip.SetTip(t, thumb is null ? "Your profile picture, blurred" : BannerTip(name));
        t.Click += (_, _) => { _banner = name; Mark(); Preview(); };
        return t;
    }

    /// <summary>The banner and picture picked so far, on the profile page behind this box, before Save (the author 2026-12-13).</summary>
    void Preview() => MiniNinjas.Ava.ProfilePage.ShowPreview(_owner, _banner, _newPicture, _dropPicture);

    void Mark()
    {
        foreach (var c in _banners.Children.OfType<Button>())
            c.BorderBrush = Brush.Parse((string?)c.Tag == _banner ? "#8BD968" : "#21FFFFFF");
        ShowCredit();
    }

    /// <summary>The banners, with small pictures of them.</summary>
    static List<(string Name, Bitmap Thumb)> Banners()
    {
        var list = new List<(string, Bitmap)>();
        foreach (var f in BannerFiles())
        {
            try { using var s = File.OpenRead(f); list.Add((System.IO.Path.GetFileName(f), Bitmap.DecodeToWidth(s, 220))); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
        return list;
    }

    /// <summary>
    /// The banners: the pictures in the launcher's <c>banners</c> folder, which ships with it.
    /// </summary>
    /// <remarks>
    /// ⚠ NOT the window's wallpapers (<c>background</c>): those change what the launcher looks like, these are what a
    /// profile can show. A profile keeps only the file's name, so online the server tells every launcher which one, and
    /// nothing is uploaded (docs/hosting_plan.md). A name this launcher doesn't have shows the blurred picture instead.
    /// </remarks>
    internal static IEnumerable<string> BannerFiles()
    {
        var dir = System.IO.Path.Combine(Api.AppDir, "banners");
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir)
            .Where(f => System.IO.Path.GetExtension(f).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Under the description: the Steam and speedrun.com links, or the way to make them.</summary>
    Control SpeedrunLine(ProfileRow p)
    {
        Control Row(string label, Button what)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = label, Width = 92, Foreground = Brush.Parse("#80FFFFFF"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(what);
            return row;
        }
        return new StackPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            Children =
            {
                Row("Steam", p.Steam is { } st ? Plain(st.Shown + "  ↗", () => _owner.Api.open_url(st.Link)) : Plain("Link in Settings", () => Show(true))),
                Row("speedrun.com", p.Speedrun is { } sr ? Plain(sr.Short + "  ↗", () => _owner.Api.open_url(sr.Link)) : Plain("Connect in Settings", () => Show(true))),
            },
        };
    }

    bool HasPicture() => !_dropPicture && _acc.MyProfile is { } p && _acc.PictureFile(p) is not null;

    void ShowPicture()
    {
        Bitmap? pic = null;
        if (_newPicture is not null) pic = Load(_newPicture);
        else if (!_dropPicture && _acc.MyProfile is { } p && _acc.PictureFile(p) is { } f) pic = Load(f);
        _picture.Content = Avatar(pic, _display.Text ?? "", 128);
        _removePicture.IsVisible = pic is not null;
    }

    async Task PickPicture()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Pick a profile picture",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Pictures") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp"] }],
        });
        if (files.FirstOrDefault() is not { } file) return;
        try
        {
            byte[] bytes;
            await using (var s = await file.OpenReadAsync())
            {
                var ms = new MemoryStream();
                var buf = new byte[81920];
                int n;
                while ((n = await s.ReadAsync(buf)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > 30 << 20) { Problem(_problem, "That picture is too big (more than 30 MB)."); return; }
                }
                bytes = ms.ToArray();
            }
            _newPicture = MakePicture(bytes);
            _dropPicture = false;
            Problem(_problem, "");
            ShowPicture();
            Preview();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Problem(_problem, "The launcher can't read that picture. Try a .png or .jpg.");
        }
    }

    /// <summary>The picture as the profile keeps it: the middle square, 256x256, PNG.</summary>
    internal static byte[] MakePicture(byte[] file)
    {
        using var full = new Bitmap(new MemoryStream(file));
        double w = full.Size.Width, h = full.Size.Height, side = Math.Min(w, h);
        if (side < 1) throw new InvalidDataException("empty picture");
        using var square = new RenderTargetBitmap(new PixelSize(PictureSize, PictureSize), new Vector(96, 96));
        using (var ctx = square.CreateDrawingContext())
        using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            ctx.DrawImage(full, new Rect((w - side) / 2, (h - side) / 2, side, side), new Rect(0, 0, PictureSize, PictureSize));
        var png = new MemoryStream();
        square.Save(png);
        return png.ToArray();
    }

    async Task Save()
    {
        var code = _country.SelectedIndex > 0 ? Profiles.Countries[_country.SelectedIndex - 1].Code : "";
        string display = _display.Text ?? "", about = _about.Text ?? "";
        byte[]? picture = _newPicture;
        bool drop = _dropPicture;
        var banner = _banner;
        var handle = _handle.Text ?? "";
        bool welcome = _welcome;
        string? bad;
        if (_acc.PasswordLogin) bad = _acc.SaveProfile(display, about, code, picture, drop, banner);
        else
        {
            // online: the server has to say yes (a new picture is uploaded), so the window doesn't wait on it
            Problem(_problem, "Saving…");
            _problem.Foreground = Brush.Parse("#B0FFFFFF");
            try
            {
                bad = await Task.Run(() => welcome ? _acc.FinishSetup(handle, display, about, code, picture, drop, banner)
                                                   : _acc.SaveProfile(display, about, code, picture, drop, banner));
            }
            catch (Exception e) { bad = "That did not work: " + e.Message; }
            _problem.Foreground = Brush.Parse("#FF9A8A");
        }
        if (bad is not null) { Problem(_problem, bad); return; }
        _finished = true;
        MiniNinjas.Ava.ProfilePage.EndPreview(_owner, refresh: false);     // ShowAccount shows what was saved
        _owner.ShowAccount();
        _owner.SetStatus(welcome ? $"Welcome, @{_acc.Me?.Name}! Your profile is made." : "Profile saved.");
        Close();
    }

    // ── the settings ────────────────────────────────────────────────────────────────────────
    Control SettingsPage()
    {
        _srName.Margin = new Thickness(0);
        _srName.PasswordChar = '•';
        _srConnect.Content = "Connect";
        Style(_srConnect, "#276B0D", true);
        _srConnect.Margin = new Thickness(8, 0, 0, 0);
        _srConnect.Click += async (_, _) => await Connect();
        _srName.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Connect(); } };
        Problem(_srProblem, "");
        ShowSpeedrun();
        Problem(_steamProblem, "");
        ShowSteam();

        var logout = MakeButton("Log out", "#12FFFFFF", false);
        logout.Click += (_, _) =>
        {
            _acc.Logout();
            _owner.ShowAccount();
            _owner.SetStatus("Logged out.");
            Close();
        };
        var close = MakeButton("Close", "#12FFFFFF", false);
        close.Click += (_, _) => Close();
        var delete = DeletePart();
        var server = ServerPart();

        return new StackPanel
        {
            Children =
            {
                Heading("Steam"),
                Words(_acc.PasswordLogin
                    ? "Link your Steam account and your profile shows it beside your name. You can use your Steam picture too."
                    : "You sign in with your Steam account, and your profile shows it beside your name. You can use your Steam picture too."),
                _steamState, _steamProblem,
                new Border { Height = 1, Background = Brush.Parse("#14FFFFFF"), Margin = new Thickness(0, 18, 0, 16) },
                Heading("speedrun.com"),
                Words("Connect your speedrun.com account and your profile gets a link to your speedrun page."),
                _srSteps,
                _srState, _srProblem,
                server,
                new Border { Height = 1, Background = Brush.Parse("#14FFFFFF"), Margin = new Thickness(0, 18, 0, 16) },
                Heading("Account"),
                Words(_acc.PasswordLogin
                    ? $"You log in with the name {_acc.Me?.Name}. Your profile is kept on this PC."
                    : "You sign in with Steam. Your profile is kept online, so it is the same on every PC you sign in on."),
                Ends(logout, close),
                delete,
            },
        };
    }

    /// <summary>
    /// Delete my account, in two steps (the author 2026-12-14: "let players delete their profile"). The server deletes everything
    /// kept about it, for good; then this PC logs out. Only where it can be (the online accounts).
    /// </summary>
    Control DeletePart()
    {
        if (!_acc.CanDeleteAccount) return new Control();
        var problem = new TextBlock();
        Problem(problem, "");
        var ask = Plain("Delete my account…", () => { });
        ask.HorizontalAlignment = HorizontalAlignment.Left;
        ask.Foreground = Brush.Parse("#FF9A8A");
        var sure = MakeButton("Delete it for good", "#8B2A20", true);
        var keep = MakeButton("Keep it", "#12FFFFFF", false);
        var confirm = new StackPanel
        {
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                Words("This deletes your account, your profile and picture, your friends, likes and achievements shown, and your " +
                      "multiplayer items, on the server, for good. It can't be undone. Signing in with Steam again later makes " +
                      "a new, empty account."),
                problem,
                Ends(keep, sure),
            },
        };
        ask.Click += (_, _) => { confirm.IsVisible = true; ask.IsVisible = false; };
        keep.Click += (_, _) => { confirm.IsVisible = false; ask.IsVisible = true; Problem(problem, ""); };
        sure.Click += async (_, _) =>
        {
            sure.IsEnabled = keep.IsEnabled = false;
            Problem(problem, "");
            string? bad;
            try { bad = await Task.Run(() => _acc.DeleteAccount()); }
            catch (Exception e) { bad = "That did not work: " + e.Message; }
            sure.IsEnabled = keep.IsEnabled = true;
            if (bad is not null) { Problem(problem, bad); return; }
            _owner.ShowAccount();
            _owner.SetStatus("Your account is deleted.");
            Close();
        };
        return new StackPanel { Margin = new Thickness(0, 14, 0, 0), Children = { ask, confirm } };
    }

    /// <summary>
    /// Admins only: the server on or off, and the banned players with Unban (the author 2026-12-14: "we need a ban button that
    /// bans a user. all admins should also have a setting too turn on and off the server"). Asks the server when shown;
    /// stays hidden where there is no server (the accounts on this PC).
    /// </summary>
    Control ServerPart()
    {
        var part = new StackPanel { IsVisible = false };
        if (!_acc.AmAdmin) return part;
        var state = new TextBlock { FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 8) };
        var problem = new TextBlock();
        Problem(problem, "");
        var toggle = MakeButton("", "#12FFFFFF", false);
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        var bansHead = new TextBlock { FontSize = 13, Foreground = Brush.Parse("#D0FFFFFF"), FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 16, 0, 4) };
        var bans = new StackPanel { Spacing = 2 };
        bool open = true;

        part.Children.Add(new Border { Height = 1, Background = Brush.Parse("#14FFFFFF"), Margin = new Thickness(0, 18, 0, 16) });
        part.Children.Add(Heading("Server"));
        part.Children.Add(Words("Only admins see this. Turned off, nobody but admins can sign in or use their online account " +
                                "until it is turned back on; they stay logged in and are told it is off. Multiplayer games " +
                                "are hosted by the players themselves and keep working."));
        part.Children.Add(state);
        part.Children.Add(toggle);
        part.Children.Add(problem);
        part.Children.Add(bansHead);
        part.Children.Add(bans);

        void Show(ServerInfo info)
        {
            open = info.Open;
            state.Text = open ? "The server is on." : "The server is off: only admins can use it.";
            state.Foreground = Brush.Parse(open ? "#8BD968" : "#FFB066");
            toggle.Content = open ? "Turn it off" : "Turn it on";
            bansHead.Text = info.Bans.Count == 0 ? "Nobody is banned." : $"Banned players ({info.Bans.Count})";
            bans.Children.Clear();
            foreach (var b in info.Bans)
            {
                var unban = Plain("Unban", () => { });
                unban.Click += async (_, _) =>
                {
                    unban.IsEnabled = false;
                    var bad = await Task.Run(() => _acc.Unban(b.Key));
                    if (bad is not null) { unban.IsEnabled = true; Problem(problem, bad); return; }
                    _owner.SetStatus($"{b.Display} is not banned any more.");
                    await Load();
                };
                var who = new TextBlock
                {
                    Text = $"{b.Display}  (@{b.Name})",
                    FontSize = 13, Foreground = Brush.Parse("#E6FFFFFF"),
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var when = b.When == DateTime.MinValue ? "" : " on " + b.When.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
                var by = new TextBlock
                {
                    Text = (b.By.Length > 0 ? "by @" + b.By : "") + when,
                    FontSize = 12, Foreground = Brush.Parse("#80FFFFFF"),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0),
                };
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
                Grid.SetColumn(by, 1);
                Grid.SetColumn(unban, 2);
                line.Children.Add(who);
                line.Children.Add(by);
                line.Children.Add(unban);
                bans.Children.Add(line);
            }
        }

        async Task Load()
        {
            ServerInfo? info;
            try { info = await Task.Run(() => _acc.ServerState()); }
            catch { info = null; }
            if (info is null) return;          // (no server here, or no answer: stays as it was)
            part.IsVisible = true;
            Show(info);
        }

        toggle.Click += async (_, _) =>
        {
            bool turnOn = !open;
            if (!turnOn && !await ConfirmDialog.Ask(this, "Are you sure you want to turn the server off?",
                    "Everyone who isn't an admin can't sign in or use their online account until an admin turns it back on.",
                    "Turn it off")) return;
            toggle.IsEnabled = false;
            Problem(problem, "");
            string? bad;
            try { bad = await Task.Run(() => _acc.SetServerOpen(turnOn)); }
            catch (Exception e) { bad = "That did not work: " + e.Message; }
            toggle.IsEnabled = true;
            if (bad is not null) { Problem(problem, bad); return; }
            _owner.SetStatus(turnOn ? "The server is on again." : "The server is off. Only admins can use it.");
            await Load();
        };
        _ = Load();
        return part;
    }

    void ShowSpeedrun()
    {
        if (_srSteps.Children.Count == 0)
        {
            var open = Plain("Open speedrun.com settings  ↗", () => _owner.Api.open_url(Profiles.SpeedrunKeyPage));
            open.HorizontalAlignment = HorizontalAlignment.Left;
            _srSteps.Children.Add(Step("1.  Log in on speedrun.com, open your settings and copy your API key."));
            _srSteps.Children.Add(open);
            _srSteps.Children.Add(Step("2.  Paste it here and press Connect. The launcher only uses it to ask speedrun.com who you are; it doesn't keep it."));
        }
        _srSteps.IsVisible = _acc.MyProfile?.Speedrun is null;
        if (_acc.MyProfile?.Speedrun is { } sr)
        {
            var off = MakeButton("Disconnect", "#12FFFFFF", false);
            off.Click += (_, _) =>
            {
                _acc.SetSpeedrun(null);
                _owner.ShowAccount();
                Problem(_srProblem, "");
                ShowSpeedrun();
                RefreshProfileLine();
            };
            var who = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "✓  Connected as " + sr.Name, Foreground = Brush.Parse("#8BD968"), FontSize = 14, FontWeight = FontWeight.SemiBold },
                    Plain(sr.Short + "  ↗", () => _owner.Api.open_url(sr.Link)),
                },
            };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
            g.Children.Add(who);
            Grid.SetColumn(off, 1);
            off.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(off);
            _srState.Content = g;
        }
        else
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
            g.Children.Add(_srName);
            Grid.SetColumn(_srConnect, 1);
            g.Children.Add(_srConnect);
            if (_srName.Parent is Panel old && old != g) old.Children.Remove(_srName);
            if (_srConnect.Parent is Panel old2 && old2 != g) old2.Children.Remove(_srConnect);
            _srState.Content = g;
        }
    }

    // ── Steam (SteamLink: Steam's own sign-in page in the browser) ──
    void ShowSteam(bool waiting = false)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        if (_acc.MyProfile?.Steam is { } st)
        {
            g.Children.Add(new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "✓  Linked to " + st.Shown, Foreground = Brush.Parse("#8BD968"), FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    Plain("Open the Steam profile  ↗", () => _owner.Api.open_url(st.Link)),
                },
            });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            if (st.Avatar.Length > 0)
            {
                var use = MakeButton("Use Steam picture", "#12FFFFFF", false);
                use.Padding = new Thickness(12, 8);
                use.Click += async (_, _) => await UseSteamPicture(st, use);
                buttons.Children.Add(use);
            }
            // (online, the Steam account is the login: it can't be unlinked)
            if (_acc.PasswordLogin)
            {
                var off = MakeButton("Unlink", "#12FFFFFF", false);
                off.Padding = new Thickness(12, 8);
                off.Click += (_, _) =>
                {
                    _acc.SetSteam(null);
                    _owner.ShowAccount();
                    Problem(_steamProblem, "");
                    ShowSteam();
                    RefreshProfileLine();
                    _owner.SetStatus("Steam unlinked.");
                };
                buttons.Children.Add(off);
            }
            Grid.SetColumn(buttons, 1);
            g.Children.Add(buttons);
        }
        else if (!_acc.PasswordLogin)
        {
            // online without Steam: a developer's test player
            g.Children.Add(new TextBlock
            {
                Text = "Test players have no Steam account.",
                Foreground = Brush.Parse("#80FFFFFF"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else if (waiting)
        {
            g.Children.Add(new TextBlock
            {
                Text = "Sign in on Steam's page in your browser, then come back here.",
                Foreground = Brush.Parse("#D0FFFFFF"),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            });
            var cancel = MakeButton("Cancel", "#12FFFFFF", false);
            cancel.Click += (_, _) => _steamWait?.Cancel();
            Grid.SetColumn(cancel, 1);
            g.Children.Add(cancel);
        }
        else
        {
            g.Children.Add(new TextBlock
            {
                Text = "Steam's own sign-in page opens in your browser. The launcher never sees your Steam password.",
                Foreground = Brush.Parse("#80FFFFFF"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            });
            var link = MakeButton("Link Steam", "#276B0D", true);
            link.Click += async (_, _) => await LinkSteam();
            Grid.SetColumn(link, 1);
            g.Children.Add(link);
        }
        _steamState.Content = g;
    }

    async Task LinkSteam()
    {
        if (_steamWait is not null) return;
        _steamWait = new CancellationTokenSource();
        Problem(_steamProblem, "");
        ShowSteam(waiting: true);
        try
        {
            var (user, bad) = await SteamLink.SignIn(url => _owner.Api.open_url(url), _steamWait.Token);
            if (user is not null && _acc.SetSteam(user) is { } taken) { user = null; bad = taken; }
            if (user is not null)
            {
                _owner.ShowAccount();
                RefreshProfileLine();
                _owner.SetStatus("Steam linked: " + user.Shown);
            }
            else if (bad is not null) Problem(_steamProblem, bad);
        }
        finally
        {
            _steamWait.Dispose();
            _steamWait = null;
        }
        if (!IsVisible) return;
        ShowSteam();
        Activate();     // back from the browser
    }

    /// <summary>The Steam picture becomes the new picture on the Profile page; Save keeps it, like a picked file.</summary>
    async Task UseSteamPicture(SteamUser st, Button button)
    {
        button.IsEnabled = false;
        button.Content = "Getting it…";
        var bytes = await SteamLink.Picture(st);
        button.IsEnabled = true;
        button.Content = "Use Steam picture";
        try
        {
            if (bytes is null) throw new InvalidDataException();
            _newPicture = MakePicture(bytes);
            _dropPicture = false;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Problem(_steamProblem, "Steam's picture could not be fetched. Try again in a moment.");
            return;
        }
        Problem(_steamProblem, "");
        ShowPicture();
        Show(false);
        Preview();
        Problem(_problem, "Your Steam picture is picked. Press Save to keep it.");
        _problem.Foreground = Brush.Parse("#8BD968");
    }

    async Task Connect()
    {
        if (!_srConnect.IsEnabled) return;
        _srConnect.IsEnabled = false;
        _srConnect.Content = "Looking…";
        Problem(_srProblem, "");
        var (user, bad) = await Profiles.ConnectSpeedrun(_srName.Text ?? "");
        _srConnect.IsEnabled = true;
        _srConnect.Content = "Connect";
        if (user is null) { Problem(_srProblem, bad ?? "That did not work."); return; }
        _acc.SetSpeedrun(user);
        _owner.ShowAccount();
        _srName.Text = "";
        ShowSpeedrun();
        RefreshProfileLine();
        _owner.SetStatus("speedrun.com connected: " + user.Name);
    }

    /// <summary>The profile page's speedrun.com line, after it was connected or taken off.</summary>
    void RefreshProfileLine()
    {
        if (_profilePage is not StackPanel s || _acc.MyProfile is not { } p) return;
        int at = s.Children.IndexOf(_about) + 1;
        if (at <= 0 || at >= s.Children.Count) return;
        s.Children[at] = SpeedrunLine(p);
    }

    // ── the round picture, here and on the button at the top ───────────────────────────────
    /// <summary>The profile picture in a circle; without one, the name's first letter on a colour of its own.</summary>
    internal static Control Avatar(Bitmap? picture, string name, double size, bool round = true)
    {
        double corner = round ? size / 2 : Math.Max(2, size / 40);
        if (picture is not null)
            return round
                ? new Ellipse { Width = size, Height = size, Fill = new ImageBrush(picture) { Stretch = Stretch.UniformToFill } }
                : new Border { Width = size, Height = size, CornerRadius = new CornerRadius(corner), ClipToBounds = true, Child = new Image { Source = picture, Stretch = Stretch.UniformToFill } };
        var trimmed = name.Trim();
        var letter = trimmed.Length > 0 ? StringInfo.GetNextTextElement(trimmed).ToUpperInvariant() : "?";
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(corner),
            Background = Brush.Parse(Colours[(int)((uint)StableHash(trimmed.ToLowerInvariant()) % Colours.Length)]),
            Child = new TextBlock
            {
                Text = letter,
                FontSize = size * 0.46,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    static readonly string[] Colours = ["#3E7A2A", "#2F6E8F", "#7A4A8F", "#9A5A2A", "#2F7F6F", "#8F3E4A", "#5A6A2A", "#4A5A9A"];

    /// <summary>The same number for the same name on every run (string.GetHashCode changes each start).</summary>
    static int StableHash(string s) { unchecked { int h = 17; foreach (var c in s) h = h * 31 + c; return h; } }

    internal static Bitmap? Load(string file)
    {
        try { return new Bitmap(new MemoryStream(File.ReadAllBytes(file))); } catch { return null; }
    }

    internal static Bitmap? Load(byte[] png)
    {
        try { return new Bitmap(new MemoryStream(png)); } catch { return null; }
    }

    // ── looks ───────────────────────────────────────────────────────────────────────────────
    static Button Tab(string text, Action click)
    {
        var b = new Button { Content = text, FontSize = 13.5, Padding = new Thickness(14, 6), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1) };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>One button at the left end, one at the right.</summary>
    static Grid Ends(Control left, Control right)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 14, 0, 0) };
        g.Children.Add(left);
        Grid.SetColumn(right, 2);
        g.Children.Add(right);
        return g;
    }

    static void Dress(Button tab, bool on)
    {
        tab.Background = Brush.Parse(on ? "#276B0D" : "#0FFFFFFF");
        tab.BorderBrush = Brush.Parse(on ? "#3A8A1A" : "#21FFFFFF");
        tab.Foreground = Brush.Parse(on ? "#FFFFFFFF" : "#A6FFFFFF");
        tab.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
    }

    static Button MakeButton(string text, string colour, bool strong)
    {
        var b = new Button { Content = text };
        Style(b, colour, strong);
        return b;
    }

    static void Style(Button b, string colour, bool strong)
    {
        b.Background = Brush.Parse(colour);
        b.Foreground = strong ? Brushes.White : Brush.Parse("#D0FFFFFF");
        b.FontWeight = strong ? FontWeight.Bold : FontWeight.Normal;
        b.FontSize = 13.5;
        b.CornerRadius = new CornerRadius(5);
        b.Padding = new Thickness(18, 8);
        b.BorderThickness = new Thickness(strong ? 0 : 1);
        b.BorderBrush = Brush.Parse("#21FFFFFF");
    }

    /// <summary>A button that looks like a link.</summary>
    /// <remarks>⚠ A button's text treats "_" as a keyboard-shortcut mark and hides it ("t.me/razkail_art" showed as
    /// "razkailart"), so it is doubled: links and Steam names keep theirs.</remarks>
    static Button Plain(string text, Action click)
    {
        var b = new Button
        {
            Content = text.Replace("_", "__"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Brush.Parse("#8BD968"),
            FontSize = 12.5,
            Padding = new Thickness(2, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.Click += (_, _) => click();
        return b;
    }

    static TextBlock Label(string text) => new()
    {
        Text = text,
        Foreground = Brush.Parse("#A6FFFFFF"),
        FontSize = 12.5,
        Margin = new Thickness(0, 0, 0, 5),
    };

    static TextBlock Step(string text) => new()
    {
        Text = text,
        Foreground = Brush.Parse("#D0FFFFFF"),
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 0),
    };

    static TextBlock Heading(string text) => new()
    {
        Text = text,
        Foreground = Brushes.White,
        FontSize = 16,
        FontWeight = FontWeight.Bold,
        Margin = new Thickness(0, 0, 0, 4),
    };

    static TextBlock Words(string text) => new()
    {
        Text = text,
        Foreground = Brush.Parse("#A6FFFFFF"),
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
    };

    static void Problem(TextBlock t, string text)
    {
        t.Text = text;
        t.IsVisible = text.Length > 0;
        t.Foreground = Brush.Parse("#FF9A8A");
        t.FontSize = 12.5;
        t.TextWrapping = TextWrapping.Wrap;
        t.Margin = new Thickness(0, 8, 0, 0);
    }
}
