using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace MiniNinjas.Ava;

/// <summary>
/// Log in, or make an account. On this PC (Dev): a name and a password, nothing else. Online (Dev online, later Live):
/// Sign in with Steam, and on a developer's PC test players too (<see cref="IAccounts.CanTestLogin"/>).
/// </summary>
internal sealed class LoginDialog : Window
{
    readonly MainWindow _owner;
    readonly TextBox _name = Box("Name"), _pass = Box("Password"), _again = Box("Password again"), _testName = Box("Test player name");
    readonly TextBlock _title = new(), _problem = new(), _askText = new(), _wait = new();
    readonly Button _go = new(), _other = new(), _steam = new(), _test = new(), _cancel = new();
    readonly CheckBox _firstSteam = new(), _agree = new();
    readonly TextBlock _agreementText = new();
    readonly Border _agreementBox = new();
    readonly Button _readIt = new();
    int _agreementVersion;
    readonly bool _online;
    bool _making, _busy;
    CancellationTokenSource? _steamWait;

    public LoginDialog(MainWindow owner)
    {
        _owner = owner;
        Title = "Log in";
        Width = 360;
        SizeToContent = SizeToContent.Height;
        Background = Brush.Parse("#14161A");
        FontFamily = new FontFamily("Segoe UI");
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        ShowInTaskbar = false;

        BoxColours(Resources);
        _name.MaxLength = 20;
        _pass.PasswordChar = '•';
        _again.PasswordChar = '•';
        _title.Foreground = Brushes.White; _title.FontSize = 20; _title.FontWeight = FontWeight.Bold; _title.Margin = new Thickness(0, 0, 0, 14);
        _problem.Foreground = Brush.Parse("#FF9A8A"); _problem.FontSize = 12.5; _problem.TextWrapping = TextWrapping.Wrap; _problem.Margin = new Thickness(0, 2, 0, 8);
        _go.HorizontalAlignment = HorizontalAlignment.Stretch; _go.HorizontalContentAlignment = HorizontalAlignment.Center;
        _go.Background = Brush.Parse("#276B0D"); _go.Foreground = Brushes.White; _go.FontWeight = FontWeight.Bold; _go.FontSize = 14;
        _go.CornerRadius = new CornerRadius(5); _go.Padding = new Thickness(0, 9); _go.IsDefault = true;
        _go.Click += async (_, _) => await Go();
        _askText.Foreground = Brush.Parse("#80FFFFFF"); _askText.FontSize = 12; _askText.VerticalAlignment = VerticalAlignment.Center;
        _other.Background = Brushes.Transparent; _other.BorderThickness = new Thickness(0); _other.Foreground = Brush.Parse("#8BD968"); _other.FontSize = 12; _other.Padding = new Thickness(6, 2);
        _other.Cursor = new Cursor(StandardCursorType.Hand);
        _other.Click += (_, _) => { _making = !_making; Dress(); };

        _online = !owner.Api.Accounts.PasswordLogin;
        Content = _online ? Online() : new StackPanel
        {
            Margin = new Thickness(26, 22, 26, 20),
            Children =
            {
                _title, _name, _pass, _again, _problem, _go,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0), Children = { _askText, _other } },
            },
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Opened += (_, _) => { if (_online) _steam.Focus(); else _name.Focus(); };
        Closed += (_, _) => _steamWait?.Cancel();       // stop waiting for Steam
        if (_online) Problem(""); else Dress();
    }

    // ── online: Sign in with Steam ──
    Control Online()
    {
        Title = _title.Text = "Log in";
        _steam.Content = "Sign in with Steam";
        _steam.HorizontalAlignment = HorizontalAlignment.Stretch; _steam.HorizontalContentAlignment = HorizontalAlignment.Center;
        _steam.Background = Brush.Parse("#276B0D"); _steam.Foreground = Brushes.White; _steam.FontWeight = FontWeight.Bold; _steam.FontSize = 14;
        _steam.CornerRadius = new CornerRadius(5); _steam.Padding = new Thickness(0, 9); _steam.IsDefault = true;
        _steam.Click += async (_, _) => await SteamSignIn();
        _wait.Text = "Sign in on Steam's page in your browser, then come back here.";
        _wait.Foreground = Brush.Parse("#B0FFFFFF"); _wait.FontSize = 12.5; _wait.TextWrapping = TextWrapping.Wrap; _wait.Margin = new Thickness(0, 10, 0, 0);
        _wait.IsVisible = false;
        _cancel.Content = "Cancel";
        _cancel.Background = Brushes.Transparent; _cancel.BorderThickness = new Thickness(0); _cancel.Foreground = Brush.Parse("#8BD968");
        _cancel.FontSize = 12; _cancel.Padding = new Thickness(0, 4); _cancel.Cursor = new Cursor(StandardCursorType.Hand);
        _cancel.IsVisible = false;
        _cancel.Click += (_, _) => _steamWait?.Cancel();

        var panel = new StackPanel
        {
            Margin = new Thickness(26, 22, 26, 20),
            Children =
            {
                _title,
                new TextBlock
                {
                    Text = "Sign in with your Steam account. Steam's own page opens in your browser. The launcher never sees your Steam password.",
                    Foreground = Brush.Parse("#B0FFFFFF"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14),
                },
                Agreement(),
                _problem, _steam, _wait, _cancel,
            },
        };
        if (_owner.Api.Accounts.CanTestLogin)
        {
            // ⚠ a developer's PC only: the developer key is in the launcher's folder there (apps/cloud/deploy.py)
            _testName.MaxLength = 20;
            _test.Content = "Log in as test player";
            _test.HorizontalAlignment = HorizontalAlignment.Stretch; _test.HorizontalContentAlignment = HorizontalAlignment.Center;
            _test.Background = Brush.Parse("#12FFFFFF"); _test.Foreground = Brushes.White; _test.FontSize = 13;
            _test.CornerRadius = new CornerRadius(5); _test.Padding = new Thickness(0, 7);
            _test.Click += async (_, _) => await TestLogin();
            _testName.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await TestLogin(); } };
            panel.Children.Add(new TextBlock
            {
                Text = "DEVELOPER: TEST PLAYERS", Foreground = Brush.Parse("#D9822B"), FontSize = 11, FontWeight = FontWeight.Bold,
                Margin = new Thickness(0, 22, 0, 4),
            });
            panel.Children.Add(new TextBlock
            {
                Text = "Log in as a test player instead. A new name makes a new one.",
                Foreground = Brush.Parse("#80FFFFFF"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
            });
            panel.Children.Add(_testName);
            _firstSteam.Content = new TextBlock { Text = "New ones start like a first Steam sign-in (the welcome)", FontSize = 12, Foreground = Brush.Parse("#B0FFFFFF") };
            _firstSteam.Margin = new Thickness(0, -4, 0, 6);
            panel.Children.Add(_firstSteam);
            panel.Children.Add(_test);
        }
        _ = LoadAgreement();
        return panel;
    }

    /// <summary>
    /// "I agree to the user agreement" + Read it. Signing in needs the tick (the author 2026-12-14: "make sure you need too agree
    /// with user agreement before being able too create account"); the words come from the server, which refuses a sign-in
    /// without the version it has now. Not pre-ticked: every sign-in ticks it.
    /// </summary>
    Control Agreement()
    {
        _agree.Content = new TextBlock { Text = "I agree to the user agreement", FontSize = 12.5, Foreground = Brush.Parse("#E0FFFFFF") };
        _agree.IsEnabled = false;
        _agree.IsCheckedChanged += (_, _) => Ready();
        _readIt.Content = "Read it";
        _readIt.Background = Brushes.Transparent; _readIt.BorderThickness = new Thickness(0); _readIt.Foreground = Brush.Parse("#8BD968");
        _readIt.FontSize = 12.5; _readIt.Padding = new Thickness(6, 2); _readIt.Cursor = new Cursor(StandardCursorType.Hand);
        _readIt.VerticalAlignment = VerticalAlignment.Center;
        _readIt.IsEnabled = false;
        _readIt.Click += (_, _) => { _agreementBox.IsVisible = !_agreementBox.IsVisible; _readIt.Content = _agreementBox.IsVisible ? "Hide it" : "Read it"; };
        _agreementText.Text = "Getting the user agreement…";
        _agreementText.Foreground = Brush.Parse("#C8FFFFFF"); _agreementText.FontSize = 12; _agreementText.TextWrapping = TextWrapping.Wrap;
        _agreementBox.Child = new ScrollViewer { MaxHeight = 260, Content = _agreementText, Padding = new Thickness(0, 0, 10, 0) };
        _agreementBox.Background = Brush.Parse("#0DFFFFFF"); _agreementBox.CornerRadius = new CornerRadius(5);
        _agreementBox.Padding = new Thickness(12, 10, 4, 10); _agreementBox.Margin = new Thickness(0, 2, 0, 8);
        _agreementBox.IsVisible = false;
        return new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 6),
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Children = { _agree, _readIt } },
                _agreementBox,
            },
        };
    }

    async Task LoadAgreement()
    {
        Ready();
        var got = await Task.Run(() => _owner.Api.Accounts.Agreement());
        if (got is not { } a)
        {
            Problem("Couldn't reach the accounts server to get the user agreement. Close this and try again in a moment.");
            return;
        }
        _agreementVersion = a.Version;
        _agreementText.Text = a.Text;
        _agree.IsEnabled = _readIt.IsEnabled = true;
        Ready();
    }

    /// <summary>Sign in only with the agreement ticked (and nothing else going on).</summary>
    void Ready() => _steam.IsEnabled = _test.IsEnabled = !_busy && _agreementVersion > 0 && _agree.IsChecked == true;

    async Task SteamSignIn()
    {
        if (_busy || !Agreed()) return;
        Busy(true);
        _wait.IsVisible = _cancel.IsVisible = true;
        _steamWait = new CancellationTokenSource();
        (bool Ok, string? Problem) r;
        try { r = await _owner.Api.Accounts.SignInWithSteam(url => _owner.Api.open_url(url), _steamWait.Token); }
        catch (Exception e) { r = (false, "That did not work: " + e.Message); }
        _wait.IsVisible = _cancel.IsVisible = false;
        Busy(false);
        if (!r.Ok) { if (r.Problem is not null) Problem(r.Problem); return; }     // (no words: cancelled)
        Done(false);
    }

    /// <summary>The tick, handed to the accounts so the sign-in carries it.</summary>
    bool Agreed()
    {
        if (_agreementVersion == 0 || _agree.IsChecked != true) { Problem("Tick that you agree to the user agreement first."); return false; }
        _owner.Api.Accounts.Agreed = _agreementVersion;
        return true;
    }

    async Task TestLogin()
    {
        if (_busy || !Agreed()) return;
        var name = _testName.Text ?? "";
        bool first = _firstSteam.IsChecked == true;
        Busy(true);
        string? bad;
        try { bad = await Task.Run(() => _owner.Api.Accounts.LoginTest(name, first)); }
        catch (Exception e) { bad = "That did not work: " + e.Message; }
        Busy(false);
        if (bad is not null) { Problem(bad); return; }
        Done(false);
    }

    void Busy(bool on)
    {
        _busy = on;
        if (_online) Ready(); else _steam.IsEnabled = _test.IsEnabled = !on;
        if (on) Problem("");
    }

    void Dress()
    {
        Title = _title.Text = _making ? "Create an account" : "Log in";
        _go.Content = _making ? "Create account" : "Log in";
        _again.IsVisible = _making;
        _askText.Text = _making ? "Already have an account?" : "New here?";
        _other.Content = _making ? "Log in" : "Create an account";
        Problem("");
    }

    void Problem(string text) { _problem.Text = text; _problem.IsVisible = text.Length > 0; }

    async Task Go()
    {
        if (_busy) return;
        string name = _name.Text ?? "", pass = _pass.Text ?? "";
        if (_making && pass != (_again.Text ?? "")) { Problem("The two passwords are not the same."); return; }
        _busy = true; _go.IsEnabled = false;
        bool making = _making;
        string? bad;
        try { bad = await Task.Run(() => making ? _owner.Api.Accounts.Create(name, pass) : _owner.Api.Accounts.Login(name, pass)); }
        catch (Exception e) { bad = "That did not work: " + e.Message; }
        _busy = false; _go.IsEnabled = true;
        if (bad is not null) { Problem(bad); return; }
        Done(making);
    }

    /// <summary>Logged in: the window shows who, and this box closes.</summary>
    void Done(bool making)
    {
        if (_owner.Api.Accounts.NeedsSetup)
        {
            // a first Steam sign-in: the welcome comes next (the @name and the profile)
            Close();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = _owner.Welcome());
            return;
        }
        Inventory.Mine();
        _owner.ShowAccount();
        _owner.RefreshIf("INVENTORY");      // (your multiplayer items unlock)
        int fresh = 0;
        try { fresh = _owner.Api.Accounts.NewItems(); } catch { }
        _owner.SetStatus((making ? $"Account made. You are logged in as {_owner.Api.Accounts.Me?.Name}." : $"Logged in as {_owner.Api.Accounts.Me?.Name}.")
                         + (fresh > 0 ? $" You got {fresh} new item{(fresh == 1 ? "" : "s")} for multiplayer (Inventory)." : ""));
        Close();
    }

    /// <summary>The theme turns a box black while it is typed in, and its hint with it: these keep them readable.</summary>
    internal static void BoxColours(Avalonia.Controls.IResourceDictionary r)
    {
        foreach (var k in new[] { "TextControlBackgroundFocused", "TextControlBackgroundPointerOver" }) r[k] = Brush.Parse("#1AFFFFFF");
        foreach (var k in new[] { "TextControlForegroundFocused", "TextControlForegroundPointerOver" }) r[k] = Brushes.White;
        foreach (var k in new[] { "TextControlPlaceholderForegroundFocused", "TextControlPlaceholderForegroundPointerOver" }) r[k] = Brush.Parse("#80FFFFFF");
        r["TextControlBorderBrushFocused"] = Brush.Parse("#8BD968");
    }

    internal static TextBox Box(string hint) => new()
    {
        Watermark = hint,
        FontSize = 14,
        Background = Brush.Parse("#0FFFFFFF"),
        Foreground = Brush.Parse("#E0FFFFFF"),
        BorderBrush = Brush.Parse("#26FFFFFF"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(10, 8),
        Margin = new Thickness(0, 0, 0, 10),
    };
}
